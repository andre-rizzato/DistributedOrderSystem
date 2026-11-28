namespace OrderService.Application.Services;

using OrderService.Domain.Aggregates;
using OrderService.Domain.Exceptions;
using OrderService.Domain.Interfaces;
using OrderService.Domain.ValueObjects;

/// <summary>
/// Application service interface for orders.
/// Orchestrates domain operations and infrastructure side effects.
/// </summary>
public interface IOrderApplicationService
{
    Task<Order?> GetOrderByIdAsync(int id, CancellationToken ct = default);
    Task<List<Order>> GetAllOrdersAsync(CancellationToken ct = default);
    Task<Order> CreateOrderAsync(IEnumerable<(Guid productId, int quantity, decimal unitPrice)> items, CancellationToken ct = default);

    /// <summary>
    /// Fulfilment status changes coming from the API. Only Shipped and Delivered are accepted:
    /// Confirmed is owned by the inventory saga, Cancelled by <see cref="CancelOrderAsync"/>.
    /// Returns false if the order doesn't exist.
    /// </summary>
    Task<bool> UpdateOrderStatusAsync(int orderId, string newStatus, CancellationToken ct = default);

    /// <summary>
    /// Confirms the order after its stock was reserved. Called by the saga consumer only, never the API.
    /// Returns false if the order doesn't exist.
    /// </summary>
    Task<bool> ConfirmOrderAsync(int orderId, CancellationToken ct = default);

    /// <summary>Cancels the order. Returns null if the order doesn't exist.</summary>
    Task<bool?> CancelOrderAsync(int orderId, CancellationToken ct = default);
}

/// <summary>
/// Application service for orders.
/// Sits between the Controllers (Presentation) and the Domain layer.
/// Responsibility: orchestrate the domain and coordinate persistence. Integration events
/// are derived from domain events and written to the outbox by the persistence layer.
/// Does NOT contain business logic — that lives in the Domain layer (aggregates, value objects, domain events).
/// </summary>
public class OrderApplicationService : IOrderApplicationService
{
    private readonly IOrderRepository _repository;
    private readonly ILogger<OrderApplicationService> _logger;

    public OrderApplicationService(
        IOrderRepository repository,
        ILogger<OrderApplicationService> logger)
    {
        _repository = repository;
        _logger = logger;
    }

    public async Task<Order?> GetOrderByIdAsync(int id, CancellationToken ct)
        => await _repository.GetByIdAsync(id, ct);

    public async Task<List<Order>> GetAllOrdersAsync(CancellationToken ct)
        => await _repository.GetAllAsync(ct);

    public async Task<Order> CreateOrderAsync(
        IEnumerable<(Guid productId, int quantity, decimal unitPrice)> items,
        CancellationToken ct)
    {
        // The Domain creates the aggregate (with invariants guaranteed by the factory method)
        // and raises OrderCreatedDomainEvent; saving it also queues the OrderCreatedEvent in
        // the outbox, in the same transaction.
        var order = Order.Create(items);
        return await _repository.AddAsync(order, ct);
    }

    public async Task<bool> UpdateOrderStatusAsync(int orderId, string newStatus, CancellationToken ct)
    {
        // API policy: validate the requested status before touching the order.
        Action<Order> apply = newStatus switch
        {
            "Shipped" => o => o.Ship(),
            "Delivered" => o => o.Deliver(),
            "Confirmed" => throw new OrderDomainException(
                "Orders are confirmed automatically once inventory is reserved; 'Confirmed' cannot be set through the API."),
            "Cancelled" => throw new OrderDomainException(
                "Use the cancel endpoint (PUT api/commands/orders/{id}/cancel) to cancel an order."),
            _ => throw new OrderDomainException(
                OrderStatus.IsKnown(newStatus)
                    ? $"Status '{newStatus}' cannot be set through the API."
                    : $"Invalid order status: '{newStatus}'.")
        };

        var order = await _repository.GetByIdAsync(orderId, ct);
        if (order is null)
        {
            _logger.LogWarning("Order {OrderId} not found for status update", orderId);
            return false;
        }

        // The Domain applies the state transition rules
        apply(order);

        await _repository.UpdateAsync(order, ct);
        _logger.LogInformation("Order {OrderId} status updated to {Status}", orderId, newStatus);

        return true;
    }

    public async Task<bool> ConfirmOrderAsync(int orderId, CancellationToken ct)
    {
        var order = await _repository.GetByIdAsync(orderId, ct);
        if (order is null)
        {
            _logger.LogWarning("Order {OrderId} not found for confirmation", orderId);
            return false;
        }

        order.Confirm();

        await _repository.UpdateAsync(order, ct);
        _logger.LogInformation("Order {OrderId} confirmed", orderId);

        return true;
    }

    public async Task<bool?> CancelOrderAsync(int orderId, CancellationToken ct)
    {
        var order = await _repository.GetByIdAsync(orderId, ct);
        if (order is null)
        {
            _logger.LogWarning("Order {OrderId} not found for cancellation", orderId);
            return null;
        }

        // The Domain enforces which states can transition to Cancelled
        order.Cancel();

        await _repository.UpdateAsync(order, ct);
        _logger.LogInformation("Order {OrderId} canceled", orderId);

        return true;
    }
}
