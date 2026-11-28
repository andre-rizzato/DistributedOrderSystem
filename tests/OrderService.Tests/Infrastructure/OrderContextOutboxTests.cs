using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using OrderService.Domain.Aggregates;
using Shared.Messages;
using Xunit;

namespace OrderService.Tests.Infrastructure;

public class OrderContextOutboxTests
{
    private static Order NewOrder() => Order.Create(new[] { (Guid.NewGuid(), 2, 10m) });

    [Fact]
    public async Task SavingNewOrder_WritesOrderCreatedOutboxRow_WithRealOrderId()
    {
        await using var context = TestOrderContext.Create();
        var order = NewOrder();

        context.Orders.Add(order);
        await context.SaveChangesAsync();

        order.Id.Should().BeGreaterThan(0);
        var row = await context.OutboxMessages.SingleAsync();
        row.Type.Should().Be(nameof(OrderCreatedEvent));
        row.ProcessedOnUtc.Should().BeNull();

        var evt = JsonSerializer.Deserialize<OrderCreatedEvent>(row.Payload)!;
        evt.OrderId.Should().Be(order.Id.ToString());
        evt.Items.Should().ContainSingle().Which.Quantity.Should().Be(2);
    }

    [Fact]
    public async Task SavingNewOrder_ClearsDomainEvents()
    {
        await using var context = TestOrderContext.Create();
        var order = NewOrder();

        context.Orders.Add(order);
        await context.SaveChangesAsync();

        order.DomainEvents.Should().BeEmpty();
    }

    [Fact]
    public async Task SavingStatusChange_WritesOrderStatusChangedOutboxRow()
    {
        var db = Guid.NewGuid().ToString();
        int orderId;
        await using (var context = TestOrderContext.Create(db))
        {
            var order = NewOrder();
            context.Orders.Add(order);
            await context.SaveChangesAsync();
            orderId = order.Id;
        }

        await using (var context = TestOrderContext.Create(db))
        {
            var order = await context.Orders.Include(o => o.Items).SingleAsync(o => o.Id == orderId);
            order.Cancel();
            await context.SaveChangesAsync();

            var row = await context.OutboxMessages.SingleAsync(m => m.Type == nameof(OrderStatusChangedEvent));
            var evt = JsonSerializer.Deserialize<OrderStatusChangedEvent>(row.Payload)!;
            evt.OrderId.Should().Be(orderId.ToString());
            evt.OldStatus.Should().Be("Pending");
            evt.NewStatus.Should().Be("Cancelled");
        }
    }

    [Fact]
    public async Task SavingWithoutDomainEvents_WritesNoOutboxRow()
    {
        await using var context = TestOrderContext.Create();
        var order = NewOrder();
        order.ClearDomainEvents();

        context.Orders.Add(order);
        await context.SaveChangesAsync();

        (await context.OutboxMessages.CountAsync()).Should().Be(0);
    }
}
