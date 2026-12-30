using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using OrderPulse.Api.Configuration;
using OrderPulse.Api.Data;
using OrderPulse.Api.Security;
using OrderPulse.Fulfillment.Contracts;

namespace OrderPulse.Api.Services;

public sealed class DatabaseStartupInitializer
{
    private const long StartupMigrationAdvisoryLockKey = 88442211L;

    private readonly IServiceProvider _services;
    private readonly NpgsqlDataSource _dataSource;
    private readonly IConfiguration _configuration;
    private readonly IOptions<DatabaseOptions> _databaseOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<DatabaseStartupInitializer> _logger;

    public DatabaseStartupInitializer(
        IServiceProvider services,
        NpgsqlDataSource dataSource,
        IConfiguration configuration,
        IOptions<DatabaseOptions> databaseOptions,
        ILogger<DatabaseStartupInitializer> logger,
        TimeProvider? timeProvider = null)
    {
        _services = services;
        _dataSource = dataSource;
        _configuration = configuration;
        _databaseOptions = databaseOptions;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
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

        await using var lockConn = await _dataSource.OpenConnectionAsync(cancellationToken);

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
            if (lockConn.State == ConnectionState.Open)
            {
                try
                {
                    await using var unlockCmd = new NpgsqlCommand($"SELECT pg_advisory_unlock({StartupMigrationAdvisoryLockKey});", lockConn);
                    await unlockCmd.ExecuteNonQueryAsync(CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to release startup migration advisory lock; session close will release it.");
                }
            }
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

        await using (var existsCmd = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM users WHERE email = @email);", conn))
        {
            existsCmd.Parameters.AddWithValue("email", email);
            var alreadyExists = await existsCmd.ExecuteScalarAsync(cancellationToken) is true;
            if (alreadyExists)
            {
                return;
            }
        }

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
        cmd.Parameters.AddWithValue("now", _timeProvider.GetUtcNow());

        var inserted = await cmd.ExecuteNonQueryAsync(cancellationToken);
        if (inserted > 0)
        {
            _logger.LogInformation("Bootstrap {Role} account '{Email}' seeded.", role, email);
        }
    }

    private async Task SeedDemoCatalogAsync(NpgsqlConnection conn, CancellationToken cancellationToken)
    {
        var demoItems = new (string Sku, string Name, decimal Price, string Currency, int Stock)[]
        {
            ("OP-KBD-PRO", "OrderPulse Mechanical Keyboard Pro", 12990.00m, "RUB", 25),
            ("OP-MSE-UL", "OrderPulse Wireless Mouse UltraLight", 6490.50m, "RUB", 40),
            ("OP-MON-27Q", "OrderPulse 27\" QHD IPS Monitor", 34990.00m, "RUB", 12)
        };

        var now = _timeProvider.GetUtcNow();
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
