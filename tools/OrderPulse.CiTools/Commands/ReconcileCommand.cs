using Dapper;
using Npgsql;

namespace OrderPulse.CiTools.Commands;

public static class ReconcileCommand
{
    public static async Task<int> ExecuteAsync(string[] args)
    {
        string? connString = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--connection-string", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                connString = args[++i];
            }
        }

        var defaultPgPort = Environment.GetEnvironmentVariable("POSTGRES_PORT") ?? "5438";
        connString ??= Environment.GetEnvironmentVariable("TEST_DB_CONNECTION")
            ?? Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")
            ?? $"Host=127.0.0.1;Port={defaultPgPort};Database=orderpulse;Username=orderpulse;Password=orderpulse_local_dev_pwd";

        await using var conn = new NpgsqlConnection(connString);
        await conn.OpenAsync();

        var totalProducts = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*)::int FROM products;");
        var totalOrders = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*)::int FROM orders;");

        var conservationViolations = await conn.ExecuteScalarAsync<int>(
            """
            SELECT COUNT(*)::int
            FROM products
            WHERE stock_available < 0
               OR stock_reserved < 0
               OR stock_total < 0
               OR (stock_available + stock_reserved) <> stock_total;
            """);

        var reservationMismatches = await conn.ExecuteScalarAsync<int>(
            """
            SELECT COUNT(*)::int
            FROM products p
            WHERE p.stock_reserved <> COALESCE((
                SELECT SUM(r.quantity)::int
                FROM inventory_reservations r
                WHERE r.product_id = p.id AND r.status = 'Active'
            ), 0);
            """);

        var orderTotalMismatches = await conn.ExecuteScalarAsync<int>(
            """
            SELECT COUNT(*)::int
            FROM orders o
            WHERE o.total_amount <> COALESCE((
                SELECT SUM(oi.quantity * oi.unit_price)
                FROM order_items oi
                WHERE oi.order_id = o.id
            ), 0);
            """);

        var stuckOutbox = await conn.ExecuteScalarAsync<int>(
            """
            SELECT COUNT(*)::int
            FROM outbox_messages
            WHERE published_at IS NULL AND retry_count >= 5;
            """);

        Console.WriteLine($"[reconcile] Checked {totalProducts} product(s) and {totalOrders} order(s):");
        Console.WriteLine($"  - Stock conservation violations : {conservationViolations}");
        Console.WriteLine($"  - Active reservation mismatches : {reservationMismatches}");
        Console.WriteLine($"  - Order total_amount mismatches : {orderTotalMismatches}");
        Console.WriteLine($"  - Stuck outbox messages (>=5)   : {stuckOutbox}");

        if (conservationViolations > 0 || reservationMismatches > 0 || orderTotalMismatches > 0 || stuckOutbox > 0)
        {
            Console.Error.WriteLine("[reconcile] FAIL: Global PostgreSQL integrity invariants violated!");
            return 1;
        }

        Console.WriteLine("[reconcile] PASS: 0 integrity discrepancies in PostgreSQL.");
        return 0;
    }
}
