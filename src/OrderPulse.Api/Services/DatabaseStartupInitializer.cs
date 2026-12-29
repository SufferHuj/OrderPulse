using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using OrderPulse.Api.Configuration;
using OrderPulse.Api.Data;
using OrderPulse.Api.Data.Entities;
using OrderPulse.Api.Security;

namespace OrderPulse.Api.Services;

public sealed class DatabaseStartupInitializer
{
    private const long StartupMigrationAdvisoryLockKey = 88442211L;

    private readonly IServiceProvider _services;
    private readonly IConfiguration _configuration;
    private readonly IOptions<DatabaseOptions> _databaseOptions;
    private readonly ILogger<DatabaseStartupInitializer> _logger;

    public DatabaseStartupInitializer(
        IServiceProvider services,
        IConfiguration configuration,
        IOptions<DatabaseOptions> databaseOptions,
        ILogger<DatabaseStartupInitializer> logger)
    {
        _services = services;
        _configuration = configuration;
        _databaseOptions = databaseOptions;
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (!_databaseOptions.Value.AutoMigrate)
        {
            return;
        }

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderPulseDbContext>();
        var passwordHasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher>();

        var connectionString = db.Database.GetConnectionString()
            ?? throw new InvalidOperationException("Database connection string is not configured.");

        await using var lockConn = new NpgsqlConnection(connectionString);
        await lockConn.OpenAsync(cancellationToken);

        await using (var lockCmd = new NpgsqlCommand($"SELECT pg_advisory_lock({StartupMigrationAdvisoryLockKey});", lockConn))
        {
            await lockCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        try
        {
            _logger.LogInformation("Applying EF Core migrations...");
            await db.Database.MigrateAsync(cancellationToken);

            await SeedBootstrapUserAsync(
                lockConn,
                passwordHasher,
                _configuration["BOOTSTRAP_ADMIN_EMAIL"],
                _configuration["BOOTSTRAP_ADMIN_PASSWORD"],
                UserRoles.Admin,
                cancellationToken);

            await SeedBootstrapUserAsync(
                lockConn,
                passwordHasher,
                _configuration["BOOTSTRAP_OPERATOR_EMAIL"],
                _configuration["BOOTSTRAP_OPERATOR_PASSWORD"],
                UserRoles.Operator,
                cancellationToken);

            if (_databaseOptions.Value.SeedDemoCatalog)
            {
                await SeedDemoCatalogAsync(lockConn, cancellationToken);
            }
        }
        finally
        {
            await using var unlockCmd = new NpgsqlCommand($"SELECT pg_advisory_unlock({StartupMigrationAdvisoryLockKey});", lockConn);
            await unlockCmd.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    private async Task SeedBootstrapUserAsync(
        NpgsqlConnection conn,
        IPasswordHasher passwordHasher,
        string? rawEmail,
        string? rawPassword,
        string role,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(rawEmail) || string.IsNullOrWhiteSpace(rawPassword))
        {
            return;
        }

        var email = rawEmail.Trim().ToLowerInvariant();
        var passwordHash = await passwordHasher.HashPasswordAsync(rawPassword);

        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO users (id, email, password_hash, role, is_active, created_at)
            VALUES (@id, @email, @hash, @role, true, @now)
            ON CONFLICT (email) DO NOTHING;
            """,
            conn);

        cmd.Parameters.AddWithValue("id", Guid.NewGuid());
        cmd.Parameters.AddWithValue("email", email);
        cmd.Parameters.AddWithValue("hash", passwordHash);
        cmd.Parameters.AddWithValue("role", role);
        cmd.Parameters.AddWithValue("now", DateTimeOffset.UtcNow);

        var inserted = await cmd.ExecuteNonQueryAsync(cancellationToken);
        if (inserted > 0)
        {
            _logger.LogInformation("Bootstrap {Role} account '{Email}' seeded.", role, email);
        }
    }

    private static async Task SeedDemoCatalogAsync(NpgsqlConnection conn, CancellationToken cancellationToken)
    {
        var demoItems = new (string Sku, string Name, decimal Price, string Currency, int Stock)[]
        {
            ("OP-KBD-PRO", "OrderPulse Mechanical Keyboard Pro", 12990.00m, "RUB", 25),
            ("OP-MSE-UL", "OrderPulse Wireless Mouse UltraLight", 6490.50m, "RUB", 40),
            ("OP-MON-27Q", "OrderPulse 27\" QHD IPS Monitor", 34990.00m, "RUB", 12)
        };

        var now = DateTimeOffset.UtcNow;
        foreach (var item in demoItems)
        {
            await using var cmd = new NpgsqlCommand(
                """
                INSERT INTO products (id, sku, name, price, currency, stock_total, stock_available, stock_reserved, is_active, updated_at)
                VALUES (@id, @sku, @name, @price, @currency, @stock, @stock, 0, true, @now)
                ON CONFLICT (sku) DO NOTHING;
                """,
                conn);

            cmd.Parameters.AddWithValue("id", Guid.NewGuid());
            cmd.Parameters.AddWithValue("sku", item.Sku);
            cmd.Parameters.AddWithValue("name", item.Name);
            cmd.Parameters.AddWithValue("price", item.Price);
            cmd.Parameters.AddWithValue("currency", item.Currency);
            cmd.Parameters.AddWithValue("stock", item.Stock);
            cmd.Parameters.AddWithValue("now", now);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
