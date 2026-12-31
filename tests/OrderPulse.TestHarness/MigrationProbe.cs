using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using OrderPulse.Api.Data;

namespace OrderPulse.TestHarness;

public sealed record MigrationReversibilityReport(
    int TablesAfterInitialUp,
    int TablesAfterDownToZero,
    int TablesAfterSecondUp,
    bool HasPendingModelChanges);

public static class MigrationProbe
{
    public static async Task<MigrationReversibilityReport> VerifyOnIsolatedDatabaseAsync(string connectionString)
    {
        var scratchDbName = $"orderpulse_mig_{Guid.NewGuid():N}";
        var adminBuilder = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Database = "postgres"
        };

        await using (var adminConn = new NpgsqlConnection(adminBuilder.ConnectionString))
        {
            await adminConn.OpenAsync();
            await using var createCmd = new NpgsqlCommand($"CREATE DATABASE \"{scratchDbName}\";", adminConn);
            await createCmd.ExecuteNonQueryAsync();
        }

        var scratchBuilder = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Database = scratchDbName,
            Pooling = false
        };

        try
        {
            var opts = new DbContextOptionsBuilder<OrderPulseDbContext>()
                .UseNpgsql(scratchBuilder.ConnectionString)
                .Options;

            await using var db = new OrderPulseDbContext(opts);
            var hasPendingChanges = db.Database.HasPendingModelChanges();
            var migrator = db.GetService<IMigrator>();

            await migrator.MigrateAsync();
            var tablesUp1 = await CountDomainTablesAsync(scratchBuilder.ConnectionString);

            await migrator.MigrateAsync("0");
            var tablesDown = await CountDomainTablesAsync(scratchBuilder.ConnectionString);

            await migrator.MigrateAsync();
            var tablesUp2 = await CountDomainTablesAsync(scratchBuilder.ConnectionString);

            return new MigrationReversibilityReport(tablesUp1, tablesDown, tablesUp2, hasPendingChanges);
        }
        finally
        {
            await using var adminConn = new NpgsqlConnection(adminBuilder.ConnectionString);
            await adminConn.OpenAsync();
            await using var dropCmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{scratchDbName}\" WITH (FORCE);", adminConn);
            await dropCmd.ExecuteNonQueryAsync();
        }
    }

    private static async Task<int> CountDomainTablesAsync(string connectionString)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            """
            SELECT COUNT(*)::int
            FROM information_schema.tables
            WHERE table_schema = 'public'
              AND table_type = 'BASE TABLE'
              AND table_name <> '__EFMigrationsHistory';
            """,
            conn);
        var result = await cmd.ExecuteScalarAsync();
        return Convert.ToInt32(result);
    }
}
