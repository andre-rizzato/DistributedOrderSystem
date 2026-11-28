namespace OrderService.Infrastructure.Outbox;

/// <summary>
/// Transactional outbox row. Written in the same DB transaction as the aggregate change it
/// describes (see OrderContext.SaveChangesAsync), so "order persisted" and "integration
/// event durably queued" are atomic - a Kafka outage at request time can't lose the event.
/// OutboxDispatcherService publishes it later, with exponential backoff, and dead-letters it
/// after too many failures instead of retrying forever.
/// </summary>
public class OutboxMessage
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Event type name (e.g. nameof(OrderCreatedEvent)) - lets the dispatcher pick the topic.</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>JSON-serialized event payload.</summary>
    public string Payload { get; set; } = string.Empty;

    public DateTime OccurredOnUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Null until the dispatcher successfully publishes this message to Kafka.</summary>
    public DateTime? ProcessedOnUtc { get; set; }

    public int Attempts { get; set; }

    /// <summary>Earliest time the dispatcher may (re)try this message. Pushed forward by backoff after each failure.</summary>
    public DateTime NextAttemptAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Set when the message gave up (too many failed attempts, or an unknown Type). Dead-lettered
    /// messages are never retried automatically; the outbox health check reports them.
    /// </summary>
    public DateTime? DeadLetteredOnUtc { get; set; }

    public string? Error { get; set; }
}
