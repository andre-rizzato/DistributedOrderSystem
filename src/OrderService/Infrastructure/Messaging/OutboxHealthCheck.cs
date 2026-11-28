namespace OrderService.Infrastructure.Messaging;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using OrderService.Infrastructure.Data;

/// <summary>
/// Reports Degraded when the outbox is not draining: any dead-lettered message, or a pending
/// message older than <see cref="MaxPendingAge"/> (Kafka down, dispatcher stuck, ...).
/// Exposed on /health.
/// </summary>
public class OutboxHealthCheck : IHealthCheck
{
    public static readonly TimeSpan MaxPendingAge = TimeSpan.FromMinutes(5);

    private readonly OrderContext _context;

    public OutboxHealthCheck(OrderContext context) => _context = context;

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        var deadLettered = await _context.OutboxMessages
            .CountAsync(m => m.DeadLetteredOnUtc != null, ct);

        var overdueThreshold = DateTime.UtcNow - MaxPendingAge;
        var overdue = await _context.OutboxMessages
            .CountAsync(m => m.ProcessedOnUtc == null
                          && m.DeadLetteredOnUtc == null
                          && m.OccurredOnUtc < overdueThreshold, ct);

        var data = new Dictionary<string, object>
        {
            ["deadLettered"] = deadLettered,
            ["pendingOlderThan5Min"] = overdue
        };

        if (deadLettered == 0 && overdue == 0)
            return HealthCheckResult.Healthy("Outbox is draining", data);

        return HealthCheckResult.Degraded(
            $"Outbox has {deadLettered} dead-lettered and {overdue} overdue message(s)", data: data);
    }
}
