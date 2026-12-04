namespace OrderService.Infrastructure.Messaging;

using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OrderService.Infrastructure.Configuration;
using OrderService.Infrastructure.Data;
using OrderService.Infrastructure.Outbox;
using Shared.Messages;

/// <summary>
/// Polls the outbox table and publishes due messages to Kafka.
///
/// - Safe with several OrderService instances: each batch is claimed with
///   SELECT ... FOR UPDATE SKIP LOCKED inside a transaction, so two dispatchers never
///   publish the same row. (Trade-off: events of one order can be published out of order
///   across instances; consumers tolerate that.)
/// - Failed publishes back off exponentially (5s, 10s, 20s ... capped at 5 min), and after
///   MaxAttempts the row is dead-lettered and logged instead of silently stuck. OutboxHealthCheck
///   reports dead-lettered and overdue rows. A successful publish requeues older dead-lettered
///   rows for message types this dispatcher recognizes.
/// - Delivery is at-least-once: if Kafka accepts a message but marking the row fails, it is
///   published again. Consumers are idempotent for that reason.
/// </summary>
public class OutboxDispatcherService : BackgroundService
{
    public const int MaxAttempts = 10;
    private const int BatchSize = 20;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan BaseRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(5);

    private readonly IServiceProvider _serviceProvider;
    private readonly IOrderEventProducer _producer;
    private readonly KafkaSettings _kafka;
    private readonly ILogger<OutboxDispatcherService> _logger;

    public OutboxDispatcherService(
        IServiceProvider serviceProvider,
        IOrderEventProducer producer,
        IOptions<KafkaSettings> kafka,
        ILogger<OutboxDispatcherService> logger)
    {
        _serviceProvider = serviceProvider;
        _producer = producer;
        _kafka = kafka.Value;
        _logger = logger;
    }

    /// <summary>
    /// Delay before the next attempt, given how many attempts have already failed:
    /// 5s × 2^(attempts−1), capped at 5 minutes.
    /// </summary>
    public static TimeSpan GetRetryDelay(int failedAttempts)
    {
        if (failedAttempts <= 0)
            return TimeSpan.Zero;

        var exponent = Math.Min(failedAttempts - 1, 16); // avoid overflow; long past the cap anyway
        var delay = TimeSpan.FromTicks(BaseRetryDelay.Ticks * (1L << exponent));
        return delay < MaxRetryDelay ? delay : MaxRetryDelay;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await DispatchPendingMessagesAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error dispatching outbox messages");
            }

            await Task.Delay(PollInterval, stoppingToken);
        }
    }

    private async Task DispatchPendingMessagesAsync(CancellationToken ct)
    {
        using var scope = _serviceProvider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<OrderContext>();

        await using var transaction = await context.Database.BeginTransactionAsync(ct);

        var now = DateTime.UtcNow;
        // Not composed further, so EF sends this SQL as-is (FOR UPDATE can't sit in a subquery).
        var pending = await context.OutboxMessages
            .FromSql($"""
                SELECT * FROM "OutboxMessages"
                WHERE "ProcessedOnUtc" IS NULL
                  AND "DeadLetteredOnUtc" IS NULL
                  AND "NextAttemptAtUtc" <= {now}
                ORDER BY "OccurredOnUtc"
                LIMIT {BatchSize}
                FOR UPDATE SKIP LOCKED
                """)
            .ToListAsync(ct);

        if (pending.Count == 0)
        {
            await transaction.CommitAsync(ct);
            return;
        }

        var publishedAny = false;
        foreach (var message in pending)
        {
            var topic = ResolveTopic(message.Type);
            if (topic is null)
            {
                DeadLetter(message, $"Unknown outbox message type '{message.Type}'");
                continue;
            }

            try
            {
                await _producer.PublishAsync(topic, BuildKey(message), message.Payload, ct);
                message.ProcessedOnUtc = DateTime.UtcNow;
                message.Error = null;
                publishedAny = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                message.Attempts++;
                message.Error = ex.Message;

                if (message.Attempts >= MaxAttempts)
                {
                    DeadLetter(message, ex.Message);
                }
                else
                {
                    message.NextAttemptAtUtc = DateTime.UtcNow + GetRetryDelay(message.Attempts);
                    _logger.LogWarning(ex,
                        "Failed to dispatch outbox message {MessageId} (attempt {Attempt}/{MaxAttempts}); next attempt at {NextAttempt:o}",
                        message.Id, message.Attempts, MaxAttempts, message.NextAttemptAtUtc);
                }
            }
        }

        if (publishedAny)
            await RequeueKnownDeadLetteredMessagesAsync(context, now, ct);

        await context.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private async Task RequeueKnownDeadLetteredMessagesAsync(
        OrderContext context,
        DateTime dispatchStartedOnUtc,
        CancellationToken ct)
    {
        var deadLettered = await context.OutboxMessages
            .FromSql($"""
                SELECT * FROM "OutboxMessages"
                WHERE "ProcessedOnUtc" IS NULL
                  AND "DeadLetteredOnUtc" IS NOT NULL
                  AND "DeadLetteredOnUtc" < {dispatchStartedOnUtc}
                  AND "Type" IN ({nameof(OrderCreatedEvent)}, {nameof(OrderStatusChangedEvent)})
                FOR UPDATE SKIP LOCKED
                """)
            .ToListAsync(ct);

        if (deadLettered.Count == 0)
            return;

        var retryAt = DateTime.UtcNow;
        foreach (var message in deadLettered)
        {
            message.DeadLetteredOnUtc = null;
            message.Attempts = 0;
            message.NextAttemptAtUtc = retryAt;
        }

        _logger.LogInformation(
            "Requeued {MessageCount} known dead-lettered outbox message(s) after a successful Kafka publish",
            deadLettered.Count);
    }

    private string? ResolveTopic(string type) => type switch
    {
        nameof(OrderCreatedEvent) => _kafka.OrderCreatedTopic,
        nameof(OrderStatusChangedEvent) => _kafka.OrderStatusChangedTopic,
        _ => null
    };

    /// <summary>
    /// Key = order-{OrderId}, so every event of one order lands on the same partition of its topic
    /// and is consumed in order.
    /// </summary>
    private static string BuildKey(OutboxMessage message)
    {
        try
        {
            using var doc = JsonDocument.Parse(message.Payload);
            if (doc.RootElement.TryGetProperty("OrderId", out var orderId))
                return $"order-{orderId.GetString()}";
        }
        catch (JsonException)
        {
            // Fall through - a bad payload still gets published under a unique key.
        }
        return message.Id.ToString();
    }

    private void DeadLetter(OutboxMessage message, string reason)
    {
        message.DeadLetteredOnUtc = DateTime.UtcNow;
        message.Error = reason;
        _logger.LogError(
            "Outbox message {MessageId} ({Type}) dead-lettered after {Attempts} attempt(s): {Reason}. " +
            "Known message types can be requeued after a later successful Kafka publish; unknown types require manual correction.",
            message.Id, message.Type, message.Attempts, reason);
    }
}
