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
        modelBuilder.Entity<User>(entity =>
        {
            entity.ToTable("users", t =>
            {
                t.HasCheckConstraint("ck_users_role", "role IN ('Customer', 'Operator', 'Admin')");
            });

            entity.HasKey(x => x.Id).HasName("pk_users");
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.Email).HasColumnName("email").HasMaxLength(255).IsRequired();
            entity.Property(x => x.PasswordHash).HasColumnName("password_hash").IsRequired();
            entity.Property(x => x.Role).HasColumnName("role").HasMaxLength(32).IsRequired();
            entity.Property(x => x.IsActive).HasColumnName("is_active").HasDefaultValue(true).IsRequired();
            entity.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();

            entity.HasIndex(x => x.Email).IsUnique().HasDatabaseName("ux_users_email");
        });

        modelBuilder.Entity<RefreshToken>(entity =>
        {
            entity.ToTable("refresh_tokens");

            entity.HasKey(x => x.Id).HasName("pk_refresh_tokens");
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.UserId).HasColumnName("user_id").IsRequired();
            entity.Property(x => x.TokenHash).HasColumnName("token_hash").HasMaxLength(128).IsRequired();
            entity.Property(x => x.FamilyId).HasColumnName("family_id").IsRequired();
            entity.Property(x => x.ExpiresAt).HasColumnName("expires_at").IsRequired();
            entity.Property(x => x.RevokedAt).HasColumnName("revoked_at");
            entity.Property(x => x.ReplacedByHash).HasColumnName("replaced_by_hash").HasMaxLength(128);
            entity.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();

            entity.HasIndex(x => x.TokenHash).IsUnique().HasDatabaseName("ux_refresh_tokens_token_hash");
            entity.HasIndex(x => x.FamilyId).HasDatabaseName("ix_refresh_tokens_family_id");

            entity.HasOne(x => x.User)
                .WithMany(u => u.RefreshTokens)
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("fk_refresh_tokens_users_user_id");
        });

        modelBuilder.Entity<Product>(entity =>
        {
            entity.ToTable("products", t =>
            {
                t.HasCheckConstraint("ck_products_price_positive", "price > 0");
                t.HasCheckConstraint("ck_products_currency", "currency IN ('RUB', 'USD', 'EUR')");
                t.HasCheckConstraint("ck_products_stock_total_non_negative", "stock_total >= 0");
                t.HasCheckConstraint("ck_products_stock_available_non_negative", "stock_available >= 0");
                t.HasCheckConstraint("ck_products_stock_reserved_non_negative", "stock_reserved >= 0");
                t.HasCheckConstraint("ck_products_stock_conservation", "stock_available + stock_reserved = stock_total");
            });

            entity.HasKey(x => x.Id).HasName("pk_products");
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.Sku).HasColumnName("sku").HasMaxLength(64).IsRequired();
            entity.Property(x => x.Name).HasColumnName("name").HasMaxLength(200).IsRequired();
            entity.Property(x => x.Price).HasColumnName("price").HasPrecision(18, 2).IsRequired();
            entity.Property(x => x.Currency).HasColumnName("currency").HasMaxLength(3).IsRequired();
            entity.Property(x => x.StockTotal).HasColumnName("stock_total").IsRequired();
            entity.Property(x => x.StockAvailable).HasColumnName("stock_available").IsRequired();
            entity.Property(x => x.StockReserved).HasColumnName("stock_reserved").IsRequired();
            entity.Property(x => x.IsActive).HasColumnName("is_active").HasDefaultValue(true).IsRequired();
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at").IsRequired();

            entity.HasIndex(x => x.Sku).IsUnique().HasDatabaseName("ux_products_sku");
        });

        modelBuilder.Entity<Order>(entity =>
        {
            entity.ToTable("orders", t =>
            {
                t.HasCheckConstraint("ck_orders_status", "status IN ('Reserved', 'Packed', 'Shipped', 'Cancelled')");
                t.HasCheckConstraint("ck_orders_currency", "currency IN ('RUB', 'USD', 'EUR')");
                t.HasCheckConstraint("ck_orders_total_amount_positive", "total_amount > 0");
            });

            entity.HasKey(x => x.Id).HasName("pk_orders");
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.UserId).HasColumnName("user_id").IsRequired();
            entity.Property(x => x.Status).HasColumnName("status").HasMaxLength(32).IsRequired();
            entity.Property(x => x.Currency).HasColumnName("currency").HasMaxLength(3).IsRequired();
            entity.Property(x => x.TotalAmount).HasColumnName("total_amount").HasPrecision(18, 2).IsRequired();
            entity.Property(x => x.AutoFulfill).HasColumnName("auto_fulfill").HasDefaultValue(false).IsRequired();
            entity.Property(x => x.IdempotencyKey).HasColumnName("idempotency_key").HasMaxLength(128);
            entity.Property(x => x.RequestHash).HasColumnName("request_hash").HasMaxLength(64);
            entity.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at").IsRequired();

            entity.HasIndex(x => new { x.UserId, x.IdempotencyKey })
                .IsUnique()
                .HasFilter("idempotency_key IS NOT NULL")
                .HasDatabaseName("ux_orders_user_idempotency_key");

            entity.HasIndex(x => x.CreatedAt).HasDatabaseName("ix_orders_created_at");

            entity.HasOne(x => x.User)
                .WithMany(u => u.Orders)
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("fk_orders_users_user_id");
        });

        modelBuilder.Entity<OrderItem>(entity =>
        {
            entity.ToTable("order_items", t =>
            {
                t.HasCheckConstraint("ck_order_items_quantity_positive", "quantity > 0");
                t.HasCheckConstraint("ck_order_items_unit_price_positive", "unit_price > 0");
            });

            entity.HasKey(x => x.Id).HasName("pk_order_items");
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.OrderId).HasColumnName("order_id").IsRequired();
            entity.Property(x => x.ProductId).HasColumnName("product_id").IsRequired();
            entity.Property(x => x.Quantity).HasColumnName("quantity").IsRequired();
            entity.Property(x => x.UnitPrice).HasColumnName("unit_price").HasPrecision(18, 2).IsRequired();

            entity.HasIndex(x => new { x.OrderId, x.ProductId })
                .IsUnique()
                .HasDatabaseName("ux_order_items_order_product");

            entity.HasOne(x => x.Order)
                .WithMany(o => o.Items)
                .HasForeignKey(x => x.OrderId)
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("fk_order_items_orders_order_id");

            entity.HasOne(x => x.Product)
                .WithMany(p => p.OrderItems)
                .HasForeignKey(x => x.ProductId)
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("fk_order_items_products_product_id");
        });

        modelBuilder.Entity<InventoryReservation>(entity =>
        {
            entity.ToTable("inventory_reservations", t =>
            {
                t.HasCheckConstraint("ck_inventory_reservations_quantity_positive", "quantity > 0");
                t.HasCheckConstraint("ck_inventory_reservations_status", "status IN ('Active', 'Committed', 'Released')");
            });

            entity.HasKey(x => x.Id).HasName("pk_inventory_reservations");
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.OrderId).HasColumnName("order_id").IsRequired();
            entity.Property(x => x.ProductId).HasColumnName("product_id").IsRequired();
            entity.Property(x => x.Quantity).HasColumnName("quantity").IsRequired();
            entity.Property(x => x.Status).HasColumnName("status").HasMaxLength(32).IsRequired();
            entity.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at").IsRequired();

            entity.HasIndex(x => new { x.OrderId, x.ProductId })
                .IsUnique()
                .HasDatabaseName("ux_inventory_reservations_order_product");

            entity.HasOne(x => x.Order)
                .WithMany(o => o.Reservations)
                .HasForeignKey(x => x.OrderId)
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("fk_inventory_reservations_orders_order_id");

            entity.HasOne(x => x.Product)
                .WithMany(p => p.Reservations)
                .HasForeignKey(x => x.ProductId)
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("fk_inventory_reservations_products_product_id");
        });

        modelBuilder.Entity<OutboxMessage>(entity =>
        {
            entity.ToTable("outbox_messages", t =>
            {
                t.HasCheckConstraint("ck_outbox_messages_retry_count_non_negative", "retry_count >= 0");
            });

            entity.HasKey(x => x.Id).HasName("pk_outbox_messages");
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.EventType).HasColumnName("event_type").HasMaxLength(100).IsRequired();
            entity.Property(x => x.RoutingKey).HasColumnName("routing_key").HasMaxLength(100).IsRequired();
            entity.Property(x => x.AggregateId).HasColumnName("aggregate_id").IsRequired();
            entity.Property(x => x.Payload).HasColumnName("payload").HasColumnType("jsonb").IsRequired();
            entity.Property(x => x.CorrelationId).HasColumnName("correlation_id").HasMaxLength(64).IsRequired();
            entity.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
            entity.Property(x => x.PublishedAt).HasColumnName("published_at");
            entity.Property(x => x.RetryCount).HasColumnName("retry_count").HasDefaultValue(0).IsRequired();
            entity.Property(x => x.LastError).HasColumnName("last_error");

            entity.HasIndex(x => x.CreatedAt)
                .HasFilter("published_at IS NULL")
                .HasDatabaseName("ix_outbox_unpublished");
        });

        modelBuilder.Entity<ProcessedMessage>(entity =>
        {
            entity.ToTable("processed_messages");

            entity.HasKey(x => new { x.MessageId, x.ConsumerName }).HasName("pk_processed_messages");
            entity.Property(x => x.MessageId).HasColumnName("message_id").IsRequired();
            entity.Property(x => x.ConsumerName).HasColumnName("consumer_name").HasMaxLength(100).IsRequired();
            entity.Property(x => x.ProcessedAt).HasColumnName("processed_at").IsRequired();
        });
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
