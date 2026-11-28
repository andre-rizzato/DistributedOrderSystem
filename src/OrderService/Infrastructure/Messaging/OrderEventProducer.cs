namespace OrderService.Infrastructure.Messaging;

using Confluent.Kafka;

/// <summary>
/// Kafka producer implementation for integration events.
/// Lives in the Infrastructure layer.
/// </summary>
public class OrderEventProducer : IOrderEventProducer, IDisposable
{
    private readonly IProducer<string, string> _producer;
    private readonly ILogger<OrderEventProducer> _logger;

    public OrderEventProducer(
        IConfiguration configuration,
        ILogger<OrderEventProducer> logger)
    {
        _logger = logger;

        var bootstrapServers = configuration["Kafka:BootstrapServers"] ?? "localhost:9092";

        var config = new ProducerConfig
        {
            BootstrapServers = bootstrapServers,
            Acks = Acks.All,
            EnableIdempotence = true,
            MaxInFlight = 5,
            MessageSendMaxRetries = 3,
            LingerMs = 10,
            // librdkafka's default is 5 minutes. The outbox dispatcher holds its row locks while
            // publishing, and retries with its own backoff, so fail fast instead.
            MessageTimeoutMs = 15000
        };

        _producer = new ProducerBuilder<string, string>(config).Build();

        _logger.LogInformation("Kafka producer initialized at {BootstrapServers}", bootstrapServers);
    }

    public async Task PublishAsync(string topic, string key, string payload, CancellationToken ct = default)
    {
        try
        {
            var message = new Message<string, string>
            {
                Key = key,
                Value = payload,
                Timestamp = new Timestamp(DateTime.UtcNow)
            };

            var result = await _producer.ProduceAsync(topic, message, ct);

            _logger.LogInformation(
                "Published message {Key} to {Topic} partition {Partition} offset {Offset}",
                key, topic, result.Partition.Value, result.Offset.Value);
        }
        catch (ProduceException<string, string> ex)
        {
            _logger.LogError(ex,
                "Unable to publish message {Key} to {Topic}: {Error}",
                key, topic, ex.Error.Reason);
            throw;
        }
    }

    public void Dispose()
    {
        try
        {
            _producer?.Flush(TimeSpan.FromSeconds(10));
            _producer?.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error releasing the Kafka producer");
        }
    }
}
