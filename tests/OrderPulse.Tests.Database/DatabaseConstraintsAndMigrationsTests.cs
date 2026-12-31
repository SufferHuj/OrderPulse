using Dapper;
using FluentAssertions;
using Npgsql;
using OrderPulse.TestHarness;
using Xunit;

namespace OrderPulse.Tests.Database;

[Collection(OrderPulseEnvironmentFixture.CollectionName)]
public sealed class DatabaseConstraintsAndMigrationsTests
{
    private readonly OrderPulseEnvironmentFixture _env;

    public DatabaseConstraintsAndMigrationsTests(OrderPulseEnvironmentFixture env)
    {
        _env = env;
    }

    [Fact]
    public async Task EfCoreMigrations_AreFullyReversible_UpDownUp_WithZeroPendingModelChanges()
    {
        var report = await MigrationProbe.VerifyOnIsolatedDatabaseAsync(_env.DbConnectionString);

        report.HasPendingModelChanges.Should().BeFalse("EF Core model snapshot must match OrderPulseDbContext");
        report.TablesAfterInitialUp.Should().Be(8);
        report.TablesAfterDownToZero.Should().Be(0, "Down migration must cleanly drop all 8 domain tables");
        report.TablesAfterSecondUp.Should().Be(8);
    }

    [Fact]
    public async Task ProductsCheckConstraints_EnforcePositivePrice_ValidCurrency_NonNegativeStocks_AndConservation()
    {
        await using var conn = new NpgsqlConnection(_env.DbConnectionString);
        await conn.OpenAsync();
        var now = DateTimeOffset.UtcNow;

        // 1. price <= 0 rejected
        await AssertPostgresViolationAsync(
            conn,
            PostgresErrorCodes.CheckViolation,
            """
            INSERT INTO products (id, sku, name, price, currency, stock_total, stock_available, stock_reserved, is_active, updated_at)
            VALUES (@Id, @Sku, 'ZeroPrice', 0.00, 'RUB', 5, 5, 0, true, @Now);
            """,
            new { Id = Guid.NewGuid(), Sku = $"DB-ZERO-{Guid.NewGuid():N}"[..18], Now = now });

        // 2. unsupported currency rejected
        await AssertPostgresViolationAsync(
            conn,
            PostgresErrorCodes.CheckViolation,
            """
            INSERT INTO products (id, sku, name, price, currency, stock_total, stock_available, stock_reserved, is_active, updated_at)
            VALUES (@Id, @Sku, 'BadCurr', 100.00, 'BTC', 5, 5, 0, true, @Now);
            """,
            new { Id = Guid.NewGuid(), Sku = $"DB-CUR-{Guid.NewGuid():N}"[..18], Now = now });

        // 3. stock_available < 0 rejected
        await AssertPostgresViolationAsync(
            conn,
            PostgresErrorCodes.CheckViolation,
            """
            INSERT INTO products (id, sku, name, price, currency, stock_total, stock_available, stock_reserved, is_active, updated_at)
            VALUES (@Id, @Sku, 'NegAvail', 100.00, 'RUB', 4, -1, 5, true, @Now);
            """,
            new { Id = Guid.NewGuid(), Sku = $"DB-NEG-{Guid.NewGuid():N}"[..18], Now = now });

        // 4. stock_available + stock_reserved != stock_total rejected (ck_products_stock_conservation)
        await AssertPostgresViolationAsync(
            conn,
            PostgresErrorCodes.CheckViolation,
            """
            INSERT INTO products (id, sku, name, price, currency, stock_total, stock_available, stock_reserved, is_active, updated_at)
            VALUES (@Id, @Sku, 'BrokenCons', 100.00, 'RUB', 10, 4, 4, true, @Now);
            """,
            new { Id = Guid.NewGuid(), Sku = $"DB-CONS-{Guid.NewGuid():N}"[..18], Now = now });
    }

    [Fact]
    public async Task DomainEnumsAndPositiveAmounts_AreEnforcedAtSqlLevel()
    {
        await using var conn = new NpgsqlConnection(_env.DbConnectionString);
        await conn.OpenAsync();
        var now = DateTimeOffset.UtcNow;

        // Invalid user role
        await AssertPostgresViolationAsync(
            conn,
            PostgresErrorCodes.CheckViolation,
            """
            INSERT INTO users (id, email, password_hash, role, is_active, created_at)
            VALUES (@Id, @Email, 'hash', 'SuperRoot', true, @Now);
            """,
            new { Id = Guid.NewGuid(), Email = $"badrole.{Guid.NewGuid():N}@db.test", Now = now });

        var userId = Guid.NewGuid();
        await conn.ExecuteAsync(
            """
            INSERT INTO users (id, email, password_hash, role, is_active, created_at)
            VALUES (@Id, @Email, 'hash', 'Customer', true, @Now);
            """,
            new { Id = userId, Email = $"dbuser.{Guid.NewGuid():N}@db.test", Now = now });

        // Invalid order status
        await AssertPostgresViolationAsync(
            conn,
            PostgresErrorCodes.CheckViolation,
            """
            INSERT INTO orders (id, user_id, status, currency, total_amount, auto_fulfill, created_at, updated_at)
            VALUES (@Id, @UserId, 'Draft', 'RUB', 100.00, false, @Now, @Now);
            """,
            new { Id = Guid.NewGuid(), UserId = userId, Now = now });

        // Non-positive order total_amount
        await AssertPostgresViolationAsync(
            conn,
            PostgresErrorCodes.CheckViolation,
            """
            INSERT INTO orders (id, user_id, status, currency, total_amount, auto_fulfill, created_at, updated_at)
            VALUES (@Id, @UserId, 'Reserved', 'RUB', 0.00, false, @Now, @Now);
            """,
            new { Id = Guid.NewGuid(), UserId = userId, Now = now });

        var orderId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        await conn.ExecuteAsync(
            """
            INSERT INTO products (id, sku, name, price, currency, stock_total, stock_available, stock_reserved, is_active, updated_at)
            VALUES (@Id, @Sku, 'ValidProd', 250.00, 'RUB', 10, 10, 0, true, @Now);
            """,
            new { Id = productId, Sku = $"DB-OK-{Guid.NewGuid():N}"[..18], Now = now });

        await conn.ExecuteAsync(
            """
            INSERT INTO orders (id, user_id, status, currency, total_amount, auto_fulfill, created_at, updated_at)
            VALUES (@Id, @UserId, 'Reserved', 'RUB', 250.00, false, @Now, @Now);
            """,
            new { Id = orderId, UserId = userId, Now = now });

        // Non-positive order_items.quantity
        await AssertPostgresViolationAsync(
            conn,
            PostgresErrorCodes.CheckViolation,
            """
            INSERT INTO order_items (id, order_id, product_id, quantity, unit_price)
            VALUES (@Id, @OrderId, @ProductId, 0, 250.00);
            """,
            new { Id = Guid.NewGuid(), OrderId = orderId, ProductId = productId });

        // Invalid inventory_reservations.status
        await AssertPostgresViolationAsync(
            conn,
            PostgresErrorCodes.CheckViolation,
            """
            INSERT INTO inventory_reservations (id, order_id, product_id, quantity, status, created_at, updated_at)
            VALUES (@Id, @OrderId, @ProductId, 1, 'Pending', @Now, @Now);
            """,
            new { Id = Guid.NewGuid(), OrderId = orderId, ProductId = productId, Now = now });
    }

    [Fact]
    public async Task ForeignKeysAndPartialUniqueIndexes_EnforceOnDeleteRestrict_AndIdempotencyScoping()
    {
        await using var conn = new NpgsqlConnection(_env.DbConnectionString);
        await conn.OpenAsync();
        var now = DateTimeOffset.UtcNow;

        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();
        foreach (var uid in new[] { userA, userB })
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO users (id, email, password_hash, role, is_active, created_at)
                VALUES (@Id, @Email, 'hash', 'Customer', true, @Now);
                """,
                new { Id = uid, Email = $"fk.{uid:N}@db.test", Now = now });
        }

        var productId = Guid.NewGuid();
        var sku = $"DB-FK-{Guid.NewGuid():N}"[..18];
        await conn.ExecuteAsync(
            """
            INSERT INTO products (id, sku, name, price, currency, stock_total, stock_available, stock_reserved, is_active, updated_at)
            VALUES (@Id, @Sku, 'FkProduct', 100.00, 'USD', 10, 8, 2, true, @Now);
            """,
            new { Id = productId, Sku = sku, Now = now });

        // Duplicate SKU must fail
        await AssertPostgresViolationAsync(
            conn,
            PostgresErrorCodes.UniqueViolation,
            """
            INSERT INTO products (id, sku, name, price, currency, stock_total, stock_available, stock_reserved, is_active, updated_at)
            VALUES (@Id, @Sku, 'DupSku', 100.00, 'USD', 5, 5, 0, true, @Now);
            """,
            new { Id = Guid.NewGuid(), Sku = sku, Now = now });

        // Multiple NULL idempotency_key orders for same user are permitted (partial index WHERE idempotency_key IS NOT NULL)
        var order1 = Guid.NewGuid();
        var order2 = Guid.NewGuid();
        foreach (var oid in new[] { order1, order2 })
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO orders (id, user_id, status, currency, total_amount, auto_fulfill, idempotency_key, created_at, updated_at)
                VALUES (@Id, @UserId, 'Reserved', 'USD', 100.00, false, NULL, @Now, @Now);
                """,
                new { Id = oid, UserId = userA, Now = now });
        }

        // Non-null idempotency_key unique per user, allowed across distinct users
        const string sharedKey = "db-idem-shared-key";
        await conn.ExecuteAsync(
            """
            INSERT INTO orders (id, user_id, status, currency, total_amount, auto_fulfill, idempotency_key, created_at, updated_at)
            VALUES (@Id, @UserId, 'Reserved', 'USD', 100.00, false, @Key, @Now, @Now);
            """,
            new { Id = Guid.NewGuid(), UserId = userA, Key = sharedKey, Now = now });

        await conn.ExecuteAsync(
            """
            INSERT INTO orders (id, user_id, status, currency, total_amount, auto_fulfill, idempotency_key, created_at, updated_at)
            VALUES (@Id, @UserId, 'Reserved', 'USD', 100.00, false, @Key, @Now, @Now);
            """,
            new { Id = Guid.NewGuid(), UserId = userB, Key = sharedKey, Now = now });

        await AssertPostgresViolationAsync(
            conn,
            PostgresErrorCodes.UniqueViolation,
            """
            INSERT INTO orders (id, user_id, status, currency, total_amount, auto_fulfill, idempotency_key, created_at, updated_at)
            VALUES (@Id, @UserId, 'Reserved', 'USD', 100.00, false, @Key, @Now, @Now);
            """,
            new { Id = Guid.NewGuid(), UserId = userA, Key = sharedKey, Now = now });

        await conn.ExecuteAsync(
            """
            INSERT INTO inventory_reservations (id, order_id, product_id, quantity, status, created_at, updated_at)
            VALUES (@Id, @OrderId, @ProductId, 2, 'Active', @Now, @Now);
            """,
            new { Id = Guid.NewGuid(), OrderId = order1, ProductId = productId, Now = now });

        // ON DELETE RESTRICT prevents deleting user with orders or product with reservations
        await AssertPostgresViolationAsync(
            conn,
            PostgresErrorCodes.ForeignKeyViolation,
            "DELETE FROM users WHERE id = @UserId;",
            new { UserId = userA });

        await AssertPostgresViolationAsync(
            conn,
            PostgresErrorCodes.ForeignKeyViolation,
            "DELETE FROM products WHERE id = @ProductId;",
            new { ProductId = productId });

        // Clean up active reservation so global reconcile remains 100% clean
        await conn.ExecuteAsync(
            "UPDATE products SET stock_reserved = 0, stock_available = 10 WHERE id = @ProductId;",
            new { ProductId = productId });
        await conn.ExecuteAsync(
            "UPDATE inventory_reservations SET status = 'Released' WHERE order_id = @OrderId;",
            new { OrderId = order1 });
    }

    [Fact]
    public async Task TransactionRollback_RestoresInventoryAndLeavesZeroOrphanedRecords()
    {
        await using var conn = new NpgsqlConnection(_env.DbConnectionString);
        await conn.OpenAsync();
        var now = DateTimeOffset.UtcNow;

        var productId = Guid.NewGuid();
        await conn.ExecuteAsync(
            """
            INSERT INTO products (id, sku, name, price, currency, stock_total, stock_available, stock_reserved, is_active, updated_at)
            VALUES (@Id, @Sku, 'RollbackProd', 500.00, 'RUB', 15, 15, 0, true, @Now);
            """,
            new { Id = productId, Sku = $"DB-RB-{Guid.NewGuid():N}"[..18], Now = now });

        var rolledBackOrderId = Guid.NewGuid();
        await using (var tx = await conn.BeginTransactionAsync())
        {
            await conn.ExecuteAsync(
                "UPDATE products SET stock_available = 10, stock_reserved = 5 WHERE id = @ProductId;",
                new { ProductId = productId },
                tx);

            var admin = await _env.LoginAsAdminAsync();
            await conn.ExecuteAsync(
                """
                INSERT INTO orders (id, user_id, status, currency, total_amount, auto_fulfill, created_at, updated_at)
                VALUES (@Id, @UserId, 'Reserved', 'RUB', 2500.00, false, @Now, @Now);
                """,
                new { Id = rolledBackOrderId, UserId = admin.User.Id, Now = now },
                tx);

            await tx.RollbackAsync();
        }

        var snap = await _env.DbVerifier.AssertProductConservationAsync(productId);
        snap.StockAvailable.Should().Be(15);
        snap.StockReserved.Should().Be(0);

        var orderExists = await conn.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM orders WHERE id = @Id);",
            new { Id = rolledBackOrderId });
        orderExists.Should().BeFalse();
    }

    private static async Task AssertPostgresViolationAsync(
        NpgsqlConnection conn,
        string expectedSqlState,
        string sql,
        object parameters)
    {
        var act = async () => await conn.ExecuteAsync(sql, parameters);
        var ex = await act.Should().ThrowAsync<PostgresException>();
        ex.Which.SqlState.Should().Be(expectedSqlState);
    }
}
