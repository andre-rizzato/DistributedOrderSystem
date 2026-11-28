using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using OrderService.Application.Services;
using OrderService.Domain.Exceptions;
using OrderService.Domain.ValueObjects;
using OrderService.Infrastructure.Data;
using OrderService.Infrastructure.Repositories;
using OrderService.Tests.Infrastructure;
using Xunit;

namespace OrderService.Tests.Application;

public class OrderApplicationServiceTests
{
    private static IOrderApplicationService CreateSut(OrderContext context) => new OrderApplicationService(
        new OrderRepository(context, NullLogger<OrderRepository>.Instance),
        NullLogger<OrderApplicationService>.Instance);

    private static async Task<int> CreateOrderAsync(IOrderApplicationService sut)
        => (await sut.CreateOrderAsync(new[] { (Guid.NewGuid(), 1, 10m) })).Id;

    [Theory]
    [InlineData("Confirmed")]
    [InlineData("Cancelled")]
    [InlineData("Pending")]
    [InlineData("NotAStatus")]
    public async Task UpdateOrderStatus_RejectsStatusesNotSettableThroughApi(string status)
    {
        await using var context = TestOrderContext.Create();
        var sut = CreateSut(context);
        var id = await CreateOrderAsync(sut);

        var act = () => sut.UpdateOrderStatusAsync(id, status);

        await act.Should().ThrowAsync<OrderDomainException>();
        (await sut.GetOrderByIdAsync(id))!.Status.Should().Be(OrderStatus.Pending);
    }

    [Fact]
    public async Task UpdateOrderStatus_ShipsConfirmedOrder()
    {
        await using var context = TestOrderContext.Create();
        var sut = CreateSut(context);
        var id = await CreateOrderAsync(sut);
        await sut.ConfirmOrderAsync(id);

        var updated = await sut.UpdateOrderStatusAsync(id, "Shipped");

        updated.Should().BeTrue();
        (await sut.GetOrderByIdAsync(id))!.Status.Should().Be(OrderStatus.Shipped);
    }

    [Fact]
    public async Task UpdateOrderStatus_UnknownOrder_ReturnsFalse()
    {
        await using var context = TestOrderContext.Create();
        var sut = CreateSut(context);

        (await sut.UpdateOrderStatusAsync(999, "Shipped")).Should().BeFalse();
    }

    [Fact]
    public async Task ConfirmOrder_Twice_IsIdempotent()
    {
        await using var context = TestOrderContext.Create();
        var sut = CreateSut(context);
        var id = await CreateOrderAsync(sut);

        await sut.ConfirmOrderAsync(id);
        var act = () => sut.ConfirmOrderAsync(id);

        await act.Should().NotThrowAsync();
        (await sut.GetOrderByIdAsync(id))!.Status.Should().Be(OrderStatus.Confirmed);
    }
}
