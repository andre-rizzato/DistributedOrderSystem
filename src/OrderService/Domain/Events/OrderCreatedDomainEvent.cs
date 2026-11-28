namespace OrderService.Domain.Events;

using OrderService.Domain.Aggregates;
using OrderService.Domain.SeedWork;

/// <summary>
/// Domain event raised when a new order is created.
/// Carries the aggregate itself rather than a snapshot of its fields: the order's Id is
/// assigned by the database on insert, after the event was raised, so whoever handles the
/// event after persistence (the outbox mapper) reads the real Id from the order.
/// </summary>
public record OrderCreatedDomainEvent(Order Order) : IDomainEvent
{
    public DateTime OccurredOn { get; } = DateTime.UtcNow;
}
