namespace OrderService.Infrastructure.Messaging;

/// <summary>
/// Publishes already-serialized integration events to Kafka.
/// Used only by OutboxDispatcherService - the outbox row already holds the JSON payload,
/// so it is sent as-is rather than being deserialized and re-serialized.
/// </summary>
public interface IOrderEventProducer
{
    /// <summary>Publishes <paramref name="payload"/> to <paramref name="topic"/>. Throws on failure.</summary>
    Task PublishAsync(string topic, string key, string payload, CancellationToken ct = default);
}
