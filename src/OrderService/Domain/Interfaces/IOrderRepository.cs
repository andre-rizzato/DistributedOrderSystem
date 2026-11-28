namespace OrderService.Domain.Interfaces;

using OrderService.Domain.Aggregates;

/// <summary>
/// Repository interface for the Order aggregate.
/// Defined in the Domain layer — the implementation lives in the Infrastructure layer.
/// Only Aggregate Roots have their own Repository.
///
/// Saving an aggregate also persists the integration events derived from its pending
/// domain events (transactional outbox), atomically with the aggregate itself. That is
/// handled by the persistence layer, so callers never deal with the outbox directly.
/// </summary>
public interface IOrderRepository
{
    Task<Order?> GetByIdAsync(int id, CancellationToken ct = default);
    Task<List<Order>> GetAllAsync(CancellationToken ct = default);
    Task<Order> AddAsync(Order order, CancellationToken ct = default);
    Task UpdateAsync(Order order, CancellationToken ct = default);
}
