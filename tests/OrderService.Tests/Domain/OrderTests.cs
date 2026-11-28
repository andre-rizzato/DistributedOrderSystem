using FluentAssertions;
using OrderService.Domain.Aggregates;
using OrderService.Domain.Events;
using OrderService.Domain.Exceptions;
using OrderService.Domain.ValueObjects;
using Xunit;

namespace OrderService.Tests.Domain;

public class OrderTests
{
    private static (Guid productId, int quantity, decimal unitPrice) Item(
        decimal unitPrice = 10m, int quantity = 1) =>
        (Guid.NewGuid(), quantity, unitPrice);

    [Fact]
    public void Create_WithValidItems_StartsAsPendingAndCalculatesTotal()
    {
        var items = new[] { Item(unitPrice: 10m, quantity: 2), Item(unitPrice: 5m, quantity: 3) };

        var order = Order.Create(items);

        order.Status.Should().Be(OrderStatus.Pending);
        order.Total.Should().Be(new Money(35m));
        order.Items.Should().HaveCount(2);
    }

    [Fact]
    public void Create_WithNoItems_ThrowsOrderDomainException()
    {
        var act = () => Order.Create(Array.Empty<(Guid, int, decimal)>());

        act.Should().Throw<OrderDomainException>()
            .WithMessage("An order must contain at least one item.");
    }

    [Fact]
    public void Create_WithInvalidItem_PropagatesOrderItemValidation()
    {
        var items = new[] { (Guid.NewGuid(), 0, 10m) };

        var act = () => Order.Create(items);

        act.Should().Throw<OrderDomainException>()
            .WithMessage("Quantity must be greater than zero.");
    }

    [Fact]
    public void Create_RaisesOrderCreatedDomainEvent()
    {
        var items = new[] { Item() };

        var order = Order.Create(items);

        order.DomainEvents.Should().ContainSingle()
            .Which.Should().BeOfType<OrderCreatedDomainEvent>();
    }

    [Fact]
    public void Confirm_FromPending_UpdatesStatusAndRaisesEvent()
    {
        var order = Order.Create(new[] { Item() });
        order.ClearDomainEvents();

        order.Confirm();

        order.Status.Should().Be(OrderStatus.Confirmed);
        var raised = order.DomainEvents.Should().ContainSingle()
            .Which.Should().BeOfType<OrderStatusChangedDomainEvent>().Subject;
        raised.OldStatus.Should().Be("Pending");
        raised.NewStatus.Should().Be("Confirmed");
    }

    [Fact]
    public void Ship_FromPending_ThrowsAndLeavesStatusUnchanged()
    {
        var order = Order.Create(new[] { Item() });

        var act = () => order.Ship();

        act.Should().Throw<OrderDomainException>();
        order.Status.Should().Be(OrderStatus.Pending);
    }

    [Fact]
    public void FullLifecycle_PendingToConfirmedToShippedToDelivered_Succeeds()
    {
        var order = Order.Create(new[] { Item() });

        order.Confirm();
        order.Ship();
        order.Deliver();

        order.Status.Should().Be(OrderStatus.Delivered);
    }

    [Fact]
    public void Cancel_FromDelivered_Throws()
    {
        var order = Order.Create(new[] { Item() });
        order.Confirm();
        order.Ship();
        order.Deliver();

        var act = () => order.Cancel();

        act.Should().Throw<OrderDomainException>();
    }

    [Fact]
    public void Confirm_WhenAlreadyConfirmed_IsNoOpWithoutEvent()
    {
        var order = Order.Create(new[] { Item() });
        order.Confirm();
        order.ClearDomainEvents();

        order.Confirm();

        order.Status.Should().Be(OrderStatus.Confirmed);
        order.DomainEvents.Should().BeEmpty();
    }

    [Fact]
    public void Cancel_WhenAlreadyCancelled_IsNoOpWithoutEvent()
    {
        var order = Order.Create(new[] { Item() });
        order.Cancel();
        order.ClearDomainEvents();

        order.Cancel();

        order.Status.Should().Be(OrderStatus.Cancelled);
        order.DomainEvents.Should().BeEmpty();
    }

    [Fact]
    public void Cancel_FromConfirmed_RaisesStatusChangedEvent()
    {
        var order = Order.Create(new[] { Item() });
        order.Confirm();
        order.ClearDomainEvents();

        order.Cancel();

        order.DomainEvents.Should().ContainSingle()
            .Which.Should().BeOfType<OrderStatusChangedDomainEvent>()
            .Which.NewStatus.Should().Be("Cancelled");
    }

    [Fact]
    public void Confirm_WhenCancelled_Throws()
    {
        var order = Order.Create(new[] { Item() });
        order.Cancel();

        var act = () => order.Confirm();

        act.Should().Throw<OrderDomainException>();
    }

    [Fact]
    public void ClearDomainEvents_RemovesAllPendingEvents()
    {
        var order = Order.Create(new[] { Item() });

        order.ClearDomainEvents();

        order.DomainEvents.Should().BeEmpty();
    }
}
