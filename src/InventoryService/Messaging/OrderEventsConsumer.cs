namespace InventoryService.Messaging;

using Confluent.Kafka;
using InventoryService.Services.Interfaces;
using Shared.Messages;
using System.Text.Json;

/// <summary>
/// Saga participant on the inventory side. Consumes two OrderService topics:
/// - order-created: reserve stock for the order (all-or-nothing) and publish the outcome
///   to inventory-reservation-result.
/// - order-status-changed: when an order is Cancelled, release the stock reserved for it.
///
/// Both topics are delivered at least once (OrderService's outbox can republish), so every
/// handler is idempotent via the ProcessedOrders table. Offsets are committed only after a
/// message was fully handled; a technical failure leaves it uncommitted for redelivery.
/// </summary>
public class OrderEventsConsumer : BackgroundService
{
    private readonly IConsumer<string, string> _consumer;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<OrderEventsConsumer> _logger;
    private readonly string _orderCreatedTopic;
    private readonly string _orderStatusChangedTopic;
    private bool _disposed = false;

    public OrderEventsConsumer(
        IConfiguration configuration,
        IServiceProvider serviceProvider,
        ILogger<OrderEventsConsumer> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;

        var bootstrapServers = configuration["Kafka:BootstrapServers"] ?? "localhost:9092";
        _orderCreatedTopic = configuration["Kafka:OrderCreatedTopic"] ?? "order-created";
        _orderStatusChangedTopic = configuration["Kafka:OrderStatusChangedTopic"] ?? "order-status-changed";
        var groupId = configuration["Kafka:ConsumerGroupId"] ?? "inventory-service";

        var config = new ConsumerConfig
        {
            BootstrapServers = bootstrapServers,
            GroupId = groupId,
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false,
            EnableAutoOffsetStore = false,
            // order-status-changed doesn't exist until OrderService's first status change;
            // let the subscription create it instead of failing every poll until then.
            AllowAutoCreateTopics = true
        };

        _consumer = new ConsumerBuilder<string, string>(config).Build();

        _logger.LogInformation(
            "Kafka consumer initialized for topics {OrderCreatedTopic}, {OrderStatusChangedTopic} with group {GroupId} at {BootstrapServers}",
            _orderCreatedTopic, _orderStatusChangedTopic, groupId, bootstrapServers);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _consumer.Subscribe(new[] { _orderCreatedTopic, _orderStatusChangedTopic });
        try
        {
            _logger.LogInformation("Starting Kafka consumer");
            // Add a delay to let the host finish starting up completely
            await Task.Delay(2000, stoppingToken);

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var consumeResult = _consumer.Consume(stoppingToken);

                    if (consumeResult?.Message == null)
                        continue;

                    _logger.LogInformation(
                        "Received message from {Topic} partition {Partition} at offset {Offset}",
                        consumeResult.Topic,
                        consumeResult.Partition.Value,
                        consumeResult.Offset.Value);

                    if (consumeResult.Topic == _orderCreatedTopic)
                        await HandleOrderCreatedAsync(consumeResult.Message.Value, stoppingToken);
                    else if (consumeResult.Topic == _orderStatusChangedTopic)
                        await HandleOrderStatusChangedAsync(consumeResult.Message.Value, stoppingToken);

                    // Commit offset after successful processing
                    _consumer.Commit(consumeResult);

                    _logger.LogInformation(
                        "Message processed and successfully committed at offset {Offset}",
                        consumeResult.Offset.Value);
                }
                catch (ConsumeException ex)
                {
                    _logger.LogError(ex, "Error consuming message: {Error}", ex.Error.Reason);

                    // Don't commit on error - the message will be reprocessed
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error processing message");

                    // Don't commit on error - the message will be reprocessed
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Kafka consumer stopped");
        }
        finally
        {
            CloseConsumer();
        }
    }

    private void CloseConsumer()
    {
        if (!_disposed && _consumer != null)
        {
            try
            {
                _consumer.Close();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error closing Kafka consumer");
            }
        }
    }

    private async Task HandleOrderCreatedAsync(string messageValue, CancellationToken ct)
    {
        var orderEvent = JsonSerializer.Deserialize<OrderCreatedEvent>(messageValue);
        if (orderEvent == null || string.IsNullOrWhiteSpace(orderEvent.OrderId))
        {
            _logger.LogWarning("Unable to deserialize OrderCreatedEvent: {Message}", messageValue);
            return;
        }

        _logger.LogInformation(
            "Processing OrderCreatedEvent for Order {OrderId} with {ItemCount} items",
            orderEvent.OrderId,
            orderEvent.Items.Count);

        var items = new List<(Guid ProductId, int Quantity)>();
        foreach (var item in orderEvent.Items)
        {
            if (!Guid.TryParse(item.ProductId, out var productId))
            {
                // A malformed event will never succeed - skip it instead of retrying forever.
                _logger.LogWarning(
                    "OrderCreatedEvent for Order {OrderId} has an invalid ProductId '{ProductId}' - skipping message",
                    orderEvent.OrderId, item.ProductId);
                return;
            }
            items.Add((productId, item.Quantity));
        }

        using var scope = _serviceProvider.CreateScope();
        var inventoryService = scope.ServiceProvider.GetRequiredService<IInventoryWorkerService>();
        var eventProducer = scope.ServiceProvider.GetRequiredService<IInventoryEventProducer>();

        // One transaction: all lines reserved and the outcome recorded, or nothing. A technical
        // failure throws, so the message is redelivered. For an order already processed this
        // returns the stored outcome without touching stock.
        var outcome = await inventoryService.ReserveOrderAsync(orderEvent.OrderId, items, ct);

        // Published every time, including for an already-processed order: if an earlier
        // publish failed (and so the offset wasn't committed), the redelivery redoes it.
        // OrderService's Confirm/Cancel are idempotent, so a duplicate result is harmless.
        await eventProducer.PublishReservationResultAsync(new InventoryReservationResultEvent
        {
            OrderId = orderEvent.OrderId,
            Success = outcome.Success,
            Reason = outcome.Reason,
            ProcessedAt = DateTime.UtcNow
        }, ct);

        _logger.LogInformation(
            "Reservation for Order {OrderId}: Success={Success}, AlreadyProcessed={AlreadyProcessed}, Reason={Reason}",
            orderEvent.OrderId, outcome.Success, outcome.AlreadyProcessed, outcome.Reason);
    }

    private async Task HandleOrderStatusChangedAsync(string messageValue, CancellationToken ct)
    {
        var statusEvent = JsonSerializer.Deserialize<OrderStatusChangedEvent>(messageValue);
        if (statusEvent == null || string.IsNullOrWhiteSpace(statusEvent.OrderId))
        {
            _logger.LogWarning("Unable to deserialize OrderStatusChangedEvent: {Message}", messageValue);
            return;
        }

        // Only cancellations concern inventory.
        if (statusEvent.NewStatus != "Cancelled")
            return;

        using var scope = _serviceProvider.CreateScope();
        var inventoryService = scope.ServiceProvider.GetRequiredService<IInventoryWorkerService>();

        var outcome = await inventoryService.ReleaseOrderAsync(statusEvent.OrderId, ct);

        _logger.LogInformation(
            "Order {OrderId} cancelled (was {OldStatus}) - release outcome: {Outcome}",
            statusEvent.OrderId, statusEvent.OldStatus, outcome);
    }

    public override void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;

            try
            {
                _consumer?.Close();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error closing Kafka consumer during dispose");
            }

            try
            {
                _consumer?.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error disposing Kafka consumer");
            }

            base.Dispose();
        }
    }
}
