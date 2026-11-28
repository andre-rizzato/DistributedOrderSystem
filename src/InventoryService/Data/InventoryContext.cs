namespace InventoryService.Data;
using InventoryService.Models;
using Microsoft.EntityFrameworkCore;

public class InventoryContext : DbContext
{
    public InventoryContext(DbContextOptions<InventoryContext> options) : base(options)
    {
    }

    public DbSet<InventoryItem> InventoryItems  => Set<InventoryItem>();
    public DbSet<ProcessedOrder> ProcessedOrders => Set<ProcessedOrder>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ProcessedOrder>(entity =>
        {
            entity.HasKey(e => e.OrderId);
            entity.Property(e => e.OrderId).HasMaxLength(64);
            entity.Property(e => e.Reason).HasMaxLength(500);
            entity.HasMany(e => e.Lines)
                .WithOne()
                .HasForeignKey(l => l.OrderId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ProcessedOrderLine>(entity =>
        {
            entity.ToTable("ProcessedOrderLines");
            entity.HasKey(e => e.Id);
        });

        modelBuilder.Entity<InventoryItem>(entity =>
        {
        
        entity.ToTable("Inventory");
        entity.HasKey(e => e.Id);
        entity.HasIndex(e => e.ProductId).IsUnique();
        entity.Property(e => e.AvailableQuantity).IsRequired();
        entity.Property(e => e.ReservedQuantity).IsRequired();
        entity.Property(e => e.LastUpdatedUtc).IsRequired();
    });
    }
}



 