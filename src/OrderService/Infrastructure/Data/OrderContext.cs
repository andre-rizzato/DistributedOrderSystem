namespace OrderService.Infrastructure.Data;

using Microsoft.EntityFrameworkCore;
using OrderService.Domain.Aggregates;
using OrderService.Domain.SeedWork;
using OrderService.Domain.ValueObjects;
using OrderService.Infrastructure.Outbox;

/// <summary>
/// EF Core DbContext for the orders bounded context.
/// Configures the mapping between DDD domain objects and the relational database.
/// Value Objects (Money, OrderStatus) are mapped via HasConversion.
/// Also dispatches pending domain events into the transactional outbox on save.
/// </summary>
public class OrderContext : DbContext
{
    public OrderContext(DbContextOptions<OrderContext> options) : base(options) { }

    public DbSet<Order> Orders => Set<Order>();
    public DbSet<OrderItem> OrderItems => Set<OrderItem>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    /// <summary>
    /// Saves changes and, in the same transaction, turns every pending domain event of the
    /// tracked aggregates into an outbox row.
    ///
    /// Two inner saves: the first one inserts/updates the aggregates (assigning DB-generated
    /// ids, which the integration events need), the second one inserts the outbox rows.
    /// Both run in one transaction (ours, or the caller's if one is already open), so either
    /// the change and its events commit together or neither does. Saves with no pending
    /// domain events behave exactly like a plain SaveChangesAsync.
    ///
    /// Only the async path is covered - nothing in OrderService calls the sync SaveChanges.
    /// </summary>
    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        var aggregates = ChangeTracker.Entries<AggregateRoot>()
            .Select(e => e.Entity)
            .Where(a => a.DomainEvents.Count > 0)
            .ToList();

        if (aggregates.Count == 0)
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);

        var ownsTransaction = Database.CurrentTransaction is null;
        await using var transaction = ownsTransaction
            ? await Database.BeginTransactionAsync(cancellationToken)
            : null;

        var outboxRows = new List<OutboxMessage>();
        try
        {
            var written = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);

            outboxRows = aggregates
                .SelectMany(a => a.DomainEvents)
                .Select(DomainEventOutboxMapper.Map)
                .OfType<OutboxMessage>()
                .ToList();

            if (outboxRows.Count > 0)
            {
                OutboxMessages.AddRange(outboxRows);
                written += await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
            }

            if (transaction is not null)
                await transaction.CommitAsync(cancellationToken);

            // Only once committed: on failure the events stay on the aggregates, so a retry
            // of the same save produces them again.
            foreach (var aggregate in aggregates)
                aggregate.ClearDomainEvents();

            return written;
        }
        catch
        {
            // Don't leave half-written outbox rows tracked as Added - a retried save would
            // insert them on top of the ones regenerated from the (uncleared) domain events.
            foreach (var row in outboxRows)
                Entry(row).State = EntityState.Detached;
            throw;
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Order>(entity =>
        {
            entity.HasKey(e => e.Id);

            // Value Object: OrderStatus -> string
            entity.Property(e => e.Status)
                .HasConversion(
                    v => v.Value,
                    v => OrderStatus.From(v))
                .IsRequired()
                .HasMaxLength(50);

            // Value Object: Money -> decimal
            entity.Property(e => e.Total)
                .HasConversion(
                    v => v.Amount,
                    v => new Money(v))
                .HasPrecision(18, 2);

            entity.Property(e => e.CreatedAt).IsRequired();

            // Ignore the DomainEvents property (must not be persisted)
            entity.Ignore(e => e.DomainEvents);

            // Configure the Items navigation to use the _items backing field
            entity.HasMany(o => o.Items)
                .WithOne()
                .HasForeignKey(i => i.OrderId)
                .OnDelete(DeleteBehavior.Cascade);

            var nav = entity.Metadata.FindNavigation(nameof(Order.Items))!;
            nav.SetPropertyAccessMode(PropertyAccessMode.Field);
        });

        modelBuilder.Entity<OrderItem>(entity =>
        {
            entity.HasKey(e => e.Id);

            // Value Object: Money -> decimal
            entity.Property(e => e.UnitPrice)
                .HasConversion(
                    v => v.Amount,
                    v => new Money(v))
                .HasPrecision(18, 2);

            entity.Property(e => e.Quantity);
            entity.Property(e => e.ProductId);
        });

        modelBuilder.Entity<OutboxMessage>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Type).IsRequired().HasMaxLength(200);
            entity.Property(e => e.Payload).IsRequired();
            entity.Property(e => e.OccurredOnUtc).IsRequired();
            entity.Property(e => e.NextAttemptAtUtc).IsRequired();

            // Covers the dispatcher's claim query (unprocessed, not dead-lettered, due).
            entity.HasIndex(e => new { e.ProcessedOnUtc, e.DeadLetteredOnUtc, e.NextAttemptAtUtc });
        });
    }
}
