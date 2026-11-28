namespace OrderService.Infrastructure.Outbox;

using System.Text.Json;
using OrderService.Domain.Events;
using OrderService.Domain.SeedWork;
using Shared.Messages;

/// <summary>
/// Translates domain events (internal to OrderService) into integration events (the shared
/// Kafka contracts) and wraps them as outbox rows. Runs after the aggregate was inserted, so
/// DB-generated ids are available.
/// </summary>
public static class DomainEventOutboxMapper
{
    /// <summary>
    /// Returns the outbox row for a domain event, or null if the event has no
    /// integration-event counterpart (it stays purely in-process).
    /// </summary>
    public static OutboxMessage? Map(IDomainEvent domainEvent) => domainEvent switch
    {
        OrderCreatedDomainEvent e => Create(nameof(OrderCreatedEvent), new OrderCreatedEvent
        {
            OrderId = e.Order.Id.ToString(),
            CreatedAt = e.Order.CreatedAt,
            Items = e.Order.Items.Select(i => new OrderItemEvent
            {
                ProductId = i.ProductId.ToString(),
                Quantity = i.Quantity
            }).ToList()
        }, e.OccurredOn),

        OrderStatusChangedDomainEvent e => Create(nameof(OrderStatusChangedEvent), new OrderStatusChangedEvent
        {
            OrderId = e.OrderId.ToString(),
            OldStatus = e.OldStatus,
            NewStatus = e.NewStatus,
            ChangedAt = e.OccurredOn
        }, e.OccurredOn),

        _ => null
    };

    private static OutboxMessage Create<T>(string type, T payload, DateTime occurredOnUtc) => new()
    {
        Type = type,
        Payload = JsonSerializer.Serialize(payload),
        OccurredOnUtc = occurredOnUtc,
        NextAttemptAtUtc = occurredOnUtc
    };
}
