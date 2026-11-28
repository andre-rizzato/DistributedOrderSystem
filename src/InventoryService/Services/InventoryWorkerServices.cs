namespace InventoryService.Services;
using InventoryService.Services.Interfaces;
using InventoryService.Cache;
using InventoryService.Data;
using InventoryService.Models;
using Microsoft.EntityFrameworkCore;
using System.Threading.Tasks;
using System.Threading;
using InventoryService.Cache.Interfaces;

public class InventoryWorkerService : IInventoryWorkerService
{
    private readonly InventoryContext _db;
    private readonly IInventoryCache _cache;
    private readonly ILogger<InventoryWorkerService> _logger;

    public InventoryWorkerService(InventoryContext db, IInventoryCache cache, ILogger<InventoryWorkerService> logger)
    {
        _db = db;
        _cache = cache;
        _logger = logger;
    }

    public async Task<bool> AdjustInventoryQuantityAsync(Guid productId, int delta, CancellationToken ct = default)
    {
        var item = await _db.InventoryItems.FirstOrDefaultAsync(i => i.ProductId == productId, ct);
        if (item == null)
        {
            _logger.LogWarning("Inventory item for product {ProductId} not found.", productId);
            return false;
        }
        var newQuantity = item.AvailableQuantity + delta;
        if (newQuantity < 0)
        {
            _logger.LogWarning("Insufficient inventory for product {ProductId}. Requested adjustment: {Delta}, Available: {AvailableQuantity}", productId, delta, item.AvailableQuantity);
            return false;
        }
        item.AvailableQuantity = newQuantity;
        item.LastUpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        await _cache.SetInventoryItemAsync(item, ct);
        return true;
    }

    public async Task<InventoryItem?> GetInventoryByProductIdAsync(Guid productId, CancellationToken ct = default)
    {
       var cachedItem =  await _cache.GetInventoryItemByProductIdAsync(productId, ct);
       if (cachedItem is not null)
       {
        _logger.LogInformation("Inventory for product {ProductId} served from cache", productId);
        return cachedItem;
       }

       var item = await _db.InventoryItems.AsNoTracking().FirstOrDefaultAsync(i => i.ProductId == productId, ct);
         if (item != null)
         {
          await _cache.SetInventoryItemAsync(item, ct);
         }
         return item;
    }

    public async Task<InventoryItem?> SetInventoryQuantityAsync(Guid productId, int quantity, CancellationToken ct = default)
    {
        var item = await _db.InventoryItems.FirstOrDefaultAsync(i => i.ProductId == productId,ct);
        if (item == null)
        {
            item = new InventoryItem
            {
                ProductId = productId,
                AvailableQuantity = quantity,
                ReservedQuantity = 0,
                LastUpdatedUtc = DateTime.UtcNow
            };
            await _db.InventoryItems.AddAsync(item, ct);
        }
        else
        {
            item.AvailableQuantity = quantity;
            item.LastUpdatedUtc = DateTime.UtcNow;
        }
        await _db.SaveChangesAsync(ct);
        await _cache.SetInventoryItemAsync(item, ct);
        return item;
    }

    public async Task<ReservationOutcome> ReserveOrderAsync(
        string orderId,
        IReadOnlyCollection<(Guid ProductId, int Quantity)> items,
        CancellationToken ct = default)
    {
        var existing = await _db.ProcessedOrders.AsNoTracking()
            .FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        if (existing is not null)
        {
            _logger.LogInformation(
                "Order {OrderId} was already processed (Success={Success}) - not reserving again",
                orderId, existing.Success);
            return new ReservationOutcome(existing.Success, existing.Reason, AlreadyProcessed: true);
        }

        // The same product can appear on several lines - check and decrement the total.
        var requested = items
            .GroupBy(i => i.ProductId)
            .Select(g => (ProductId: g.Key, Quantity: g.Sum(i => i.Quantity)))
            .ToList();
        var productIds = requested.Select(r => r.ProductId).ToList();

        await using var transaction = await _db.Database.BeginTransactionAsync(ct);

        var stock = await _db.InventoryItems
            .Where(i => productIds.Contains(i.ProductId))
            .ToDictionaryAsync(i => i.ProductId, ct);

        string? failureReason = null;
        foreach (var (productId, quantity) in requested)
        {
            if (!stock.TryGetValue(productId, out var item))
            {
                failureReason = $"Product {productId} has no inventory record";
                break;
            }
            if (item.AvailableQuantity < quantity)
            {
                failureReason = $"Insufficient inventory for product {productId} (requested {quantity}, available {item.AvailableQuantity})";
                break;
            }
        }

        var now = DateTime.UtcNow;
        var processed = new ProcessedOrder
        {
            OrderId = orderId,
            Success = failureReason is null,
            Reason = failureReason,
            ProcessedAtUtc = now
        };

        // All-or-nothing: stock changes only if every line can be served.
        if (failureReason is null)
        {
            foreach (var (productId, quantity) in requested)
            {
                var item = stock[productId];
                item.AvailableQuantity -= quantity;
                item.LastUpdatedUtc = now;
                processed.Lines.Add(new ProcessedOrderLine { OrderId = orderId, ProductId = productId, Quantity = quantity });
            }
        }

        // Stock changes and the idempotency record commit together. A concurrent duplicate
        // fails here on the OrderId primary key, rolls back, and is redelivered.
        _db.ProcessedOrders.Add(processed);
        await _db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        if (processed.Success)
        {
            foreach (var (productId, _) in requested)
                await _cache.SetInventoryItemAsync(stock[productId], ct);
        }
        else
        {
            _logger.LogWarning("Reservation failed for Order {OrderId}: {Reason}", orderId, failureReason);
        }

        return new ReservationOutcome(processed.Success, processed.Reason, AlreadyProcessed: false);
    }

    public async Task<ReleaseOutcome> ReleaseOrderAsync(string orderId, CancellationToken ct = default)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(ct);

        var now = DateTime.UtcNow;
        var processed = await _db.ProcessedOrders
            .Include(p => p.Lines)
            .FirstOrDefaultAsync(p => p.OrderId == orderId, ct);

        if (processed is null)
        {
            // The cancellation overtook the OrderCreatedEvent (different topics, no ordering
            // between them). Record the order as failed, so the late OrderCreatedEvent hits the
            // "already processed" branch and reserves nothing.
            _db.ProcessedOrders.Add(new ProcessedOrder
            {
                OrderId = orderId,
                Success = false,
                Reason = "Order was cancelled before its stock was reserved",
                ProcessedAtUtc = now,
                ReleasedAtUtc = now
            });
            await _db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            _logger.LogInformation("Order {OrderId} cancelled before reservation - recorded so it is never reserved", orderId);
            return ReleaseOutcome.CancelledBeforeReservation;
        }

        if (!processed.Success || processed.ReleasedAtUtc is not null)
        {
            await transaction.CommitAsync(ct);
            return ReleaseOutcome.NothingToRelease;
        }

        var productIds = processed.Lines.Select(l => l.ProductId).ToList();
        var stock = await _db.InventoryItems
            .Where(i => productIds.Contains(i.ProductId))
            .ToDictionaryAsync(i => i.ProductId, ct);

        foreach (var line in processed.Lines)
        {
            if (!stock.TryGetValue(line.ProductId, out var item))
            {
                _logger.LogWarning(
                    "Cannot release {Quantity} unit(s) of Product {ProductId} for Order {OrderId}: inventory record no longer exists",
                    line.Quantity, line.ProductId, orderId);
                continue;
            }
            item.AvailableQuantity += line.Quantity;
            item.LastUpdatedUtc = now;
        }

        processed.ReleasedAtUtc = now;
        await _db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        foreach (var item in stock.Values)
            await _cache.SetInventoryItemAsync(item, ct);

        _logger.LogInformation("Released stock reserved for cancelled Order {OrderId}", orderId);
        return ReleaseOutcome.Released;
    }
}
