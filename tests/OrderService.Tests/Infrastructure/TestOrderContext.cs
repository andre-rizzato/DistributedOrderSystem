using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using OrderService.Infrastructure.Data;

namespace OrderService.Tests.Infrastructure;

internal static class TestOrderContext
{
    /// <summary>
    /// OrderContext on EF InMemory. InMemory has no transactions; OrderContext.SaveChangesAsync
    /// opens one, so the "transaction ignored" warning (an error by default) is suppressed.
    /// </summary>
    public static OrderContext Create(string? databaseName = null)
    {
        var options = new DbContextOptionsBuilder<OrderContext>()
            .UseInMemoryDatabase(databaseName ?? Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new OrderContext(options);
    }
}
