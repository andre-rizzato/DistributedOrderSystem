namespace InventoryService.Services.Interfaces;
using InventoryService.Models;

/// <summary>Outcome of reserving stock for an order.</summary>
/// <param name="AlreadyProcessed">True if the order had been handled before; nothing changed this time.</param>
public record ReservationOutcome(bool Success, string? Reason, bool AlreadyProcessed);

public enum ReleaseOutcome
{
    /// <summary>Reserved stock was added back.</summary>
    Released,
    /// <summary>Nothing reserved, or already released - no change.</summary>
    NothingToRelease,
    /// <summary>The order was unknown; it's now recorded as failed so a late OrderCreatedEvent reserves nothing.</summary>
    CancelledBeforeReservation
}

public interface IInventoryWorkerService
{
    Task<InventoryItem?> GetInventoryByProductIdAsync(Guid productId, CancellationToken ct = default);
    Task<InventoryItem?> SetInventoryQuantityAsync(Guid productId, int quantity, CancellationToken ct = default);
    Task<bool> AdjustInventoryQuantityAsync(Guid productId, int delta, CancellationToken ct = default);

    /// <summary>
    /// Reserves stock for every line of an order, all-or-nothing, in one transaction, and records
    /// the outcome. Idempotent: for an order already processed it returns the stored outcome
    /// without changing stock.
    /// </summary>
    Task<ReservationOutcome> ReserveOrderAsync(string orderId, IReadOnlyCollection<(Guid ProductId, int Quantity)> items, CancellationToken ct = default);

    /// <summary>
    /// Gives back the stock reserved for a cancelled order. Idempotent.
    /// </summary>
    Task<ReleaseOutcome> ReleaseOrderAsync(string orderId, CancellationToken ct = default);
}
