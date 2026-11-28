using FluentAssertions;
using InventoryService.Cache.Interfaces;
using InventoryService.Data;
using InventoryService.Models;
using InventoryService.Services;
using InventoryService.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace InventoryService.Tests;

/// <summary>Saga-side behaviour: idempotent all-or-nothing reservation and release on cancel.</summary>
public class OrderReservationTests
{
    private static readonly Guid ProductA = Guid.NewGuid();
    private static readonly Guid ProductB = Guid.NewGuid();

    private static InventoryContext CreateContext()
    {
        // InMemory has no transactions; the reservation methods open one.
        var options = new DbContextOptionsBuilder<InventoryContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new InventoryContext(options);
    }

    private static async Task<InventoryWorkerService> CreateSutAsync(InventoryContext context, int stockA = 10, int stockB = 10)
    {
        context.InventoryItems.AddRange(
            new InventoryItem { ProductId = ProductA, AvailableQuantity = stockA },
            new InventoryItem { ProductId = ProductB, AvailableQuantity = stockB });
        await context.SaveChangesAsync();
        return new InventoryWorkerService(context, new Mock<IInventoryCache>().Object, NullLogger<InventoryWorkerService>.Instance);
    }

    private static async Task<int> StockAsync(InventoryContext context, Guid productId)
        => (await context.InventoryItems.AsNoTracking().SingleAsync(i => i.ProductId == productId)).AvailableQuantity;

    [Fact]
    public async Task Reserve_WithEnoughStock_DecrementsEveryLine()
    {
        using var context = CreateContext();
        var sut = await CreateSutAsync(context);

        var outcome = await sut.ReserveOrderAsync("1", new[] { (ProductA, 3), (ProductB, 4) });

        outcome.Should().Be(new ReservationOutcome(true, null, AlreadyProcessed: false));
        (await StockAsync(context, ProductA)).Should().Be(7);
        (await StockAsync(context, ProductB)).Should().Be(6);
    }

    [Fact]
    public async Task Reserve_SameProductOnTwoLines_ChecksTheTotal()
    {
        using var context = CreateContext();
        var sut = await CreateSutAsync(context, stockA: 5);

        var outcome = await sut.ReserveOrderAsync("1", new[] { (ProductA, 3), (ProductA, 3) });

        outcome.Success.Should().BeFalse();
        (await StockAsync(context, ProductA)).Should().Be(5);
    }

    [Fact]
    public async Task Reserve_WithInsufficientStock_ChangesNothingAndRecordsFailure()
    {
        using var context = CreateContext();
        var sut = await CreateSutAsync(context, stockB: 1);

        var outcome = await sut.ReserveOrderAsync("1", new[] { (ProductA, 3), (ProductB, 4) });

        outcome.Success.Should().BeFalse();
        outcome.Reason.Should().Contain(ProductB.ToString());
        (await StockAsync(context, ProductA)).Should().Be(10);
        (await StockAsync(context, ProductB)).Should().Be(1);
        (await context.ProcessedOrders.SingleAsync()).Success.Should().BeFalse();
    }

    [Fact]
    public async Task Reserve_UnknownProduct_Fails()
    {
        using var context = CreateContext();
        var sut = await CreateSutAsync(context);

        var outcome = await sut.ReserveOrderAsync("1", new[] { (Guid.NewGuid(), 1) });

        outcome.Success.Should().BeFalse();
    }

    [Fact]
    public async Task Reserve_SameOrderTwice_DecrementsOnlyOnce()
    {
        using var context = CreateContext();
        var sut = await CreateSutAsync(context);

        await sut.ReserveOrderAsync("1", new[] { (ProductA, 3) });
        var second = await sut.ReserveOrderAsync("1", new[] { (ProductA, 3) });

        second.Should().Be(new ReservationOutcome(true, null, AlreadyProcessed: true));
        (await StockAsync(context, ProductA)).Should().Be(7);
    }

    [Fact]
    public async Task Release_AfterReservation_RestoresStockOnce()
    {
        using var context = CreateContext();
        var sut = await CreateSutAsync(context);
        await sut.ReserveOrderAsync("1", new[] { (ProductA, 3), (ProductB, 4) });

        var first = await sut.ReleaseOrderAsync("1");
        var second = await sut.ReleaseOrderAsync("1");

        first.Should().Be(ReleaseOutcome.Released);
        second.Should().Be(ReleaseOutcome.NothingToRelease);
        (await StockAsync(context, ProductA)).Should().Be(10);
        (await StockAsync(context, ProductB)).Should().Be(10);
    }

    [Fact]
    public async Task Release_AfterFailedReservation_ChangesNothing()
    {
        using var context = CreateContext();
        var sut = await CreateSutAsync(context, stockA: 1);
        await sut.ReserveOrderAsync("1", new[] { (ProductA, 3) });

        var outcome = await sut.ReleaseOrderAsync("1");

        outcome.Should().Be(ReleaseOutcome.NothingToRelease);
        (await StockAsync(context, ProductA)).Should().Be(1);
    }

    [Fact]
    public async Task CancelArrivingBeforeReservation_PreventsTheLateReservation()
    {
        using var context = CreateContext();
        var sut = await CreateSutAsync(context);

        var release = await sut.ReleaseOrderAsync("1");
        var reserve = await sut.ReserveOrderAsync("1", new[] { (ProductA, 3) });

        release.Should().Be(ReleaseOutcome.CancelledBeforeReservation);
        reserve.Success.Should().BeFalse();
        reserve.AlreadyProcessed.Should().BeTrue();
        (await StockAsync(context, ProductA)).Should().Be(10);
    }
}
