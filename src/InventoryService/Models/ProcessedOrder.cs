namespace InventoryService.Models;

/// <summary>
/// Idempotency record for the order/inventory saga: one row per order InventoryService has
/// handled. OrderCreatedEvent is delivered at least once (outbox + Kafka), so before touching
/// stock the consumer checks this table and, for an order it already handled, just republishes
/// the stored outcome instead of decrementing again.
/// </summary>
public class ProcessedOrder
{
    /// <summary>OrderService's order id (primary key - a concurrent duplicate insert fails).</summary>
    public string OrderId { get; set; } = string.Empty;

    /// <summary>True if stock was reserved for every line.</summary>
    public bool Success { get; set; }

    /// <summary>Why the reservation failed (out of stock, unknown product, cancelled first).</summary>
    public string? Reason { get; set; }

    public DateTime ProcessedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Set once reserved stock was given back because the order was cancelled.</summary>
    public DateTime? ReleasedAtUtc { get; set; }

    /// <summary>What was reserved (empty when Success is false) - used to release it on cancellation.</summary>
    public List<ProcessedOrderLine> Lines { get; set; } = new();
}

public class ProcessedOrderLine
{
    public int Id { get; set; }
    public string OrderId { get; set; } = string.Empty;
    public Guid ProductId { get; set; }
    public int Quantity { get; set; }
}
