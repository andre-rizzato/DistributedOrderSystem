namespace Shared.Messages;

/// <summary>
/// Published by OrderService (through its transactional outbox) whenever an order changes
/// status, on topic "order-status-changed".
///
/// InventoryService consumes it to release stock reserved for an order that was later
/// cancelled. Other services (e.g. notifications, the frontend) can use it to learn about
/// Confirmed/Shipped/Delivered/Cancelled without polling OrderService.
/// </summary>
public record OrderStatusChangedEvent
{
    /// <summary>Same OrderId carried by the order's OrderCreatedEvent.</summary>
    public string OrderId { get; init; } = string.Empty;

    public string OldStatus { get; init; } = string.Empty;

    public string NewStatus { get; init; } = string.Empty;

    /// <summary>UTC timestamp of when the status change happened in the domain.</summary>
    public DateTime ChangedAt { get; init; }
}
