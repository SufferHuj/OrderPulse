using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using OrderPulse.Api.Data.Entities;

namespace OrderPulse.Api.Data;

public sealed class OrderPulseDbContext : DbContext
{
    public OrderPulseDbContext(DbContextOptions<OrderPulseDbContext> options)
        : base(options)
    {
    }

    public DbSet<User> Users => Set<User>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<Product> Products => Set<Product>();
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<OrderItem> OrderItems => Set<OrderItem>();
    public DbSet<InventoryReservation> InventoryReservations => Set<InventoryReservation>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
    public DbSet<ProcessedMessage> ProcessedMessages => Set<ProcessedMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(OrderPulseDbContext).Assembly);
    }
}

public sealed class OrderPulseDesignTimeDbContextFactory : IDesignTimeDbContextFactory<OrderPulseDbContext>
{
    public OrderPulseDbContext CreateDbContext(string[] args)
    {
        var optionsBuilder = new DbContextOptionsBuilder<OrderPulseDbContext>();
        var connString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")
            ?? "Host=127.0.0.1;Port=5432;Database=orderpulse;Username=orderpulse;Password=orderpulse_local_dev_pwd";
        optionsBuilder.UseNpgsql(connString);
        return new OrderPulseDbContext(optionsBuilder.Options);
    }
}
