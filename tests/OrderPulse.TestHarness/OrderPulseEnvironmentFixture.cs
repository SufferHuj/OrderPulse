using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Npgsql;
using OrderPulse.Api;
using OrderPulse.Api.Data;
using OrderPulse.QaFramework.Api;
using OrderPulse.QaFramework.Config;
using OrderPulse.QaFramework.Contracts;
using OrderPulse.QaFramework.Data;
using OrderPulse.QaFramework.Db;
using OrderPulse.QaFramework.Grpc;
using OrderPulse.QaFramework.Http;
using OrderPulse.QaFramework.RabbitMq;
using OrderPulse.QaFramework.Realtime;
using OrderPulse.QaFramework.Security;
using OrderPulse.QaFramework.Webhooks;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Xunit;

namespace OrderPulse.TestHarness;

[CollectionDefinition(Name)]
public sealed class OrderPulseIntegrationCollection : ICollectionFixture<OrderPulseEnvironmentFixture>
{
    public const string Name = "OrderPulseIntegration";
}

public sealed record MigrationReversibilityReport(
    int TablesAfterInitialUp,
    int TablesAfterDownToZero,
    int TablesAfterSecondUp,
    bool HasPendingModelChanges);

public sealed class OrderPulseEnvironmentFixture : IAsyncLifetime
{
    public const string TestInternalSecret = "test-harness-internal-realtime-secret-2026!";

    private PostgreSqlContainer? _postgresContainer;
    private RabbitMqContainer? _rabbitContainer;
    private WebApplication? _app;
    private HttpClient? _sharedHttpClient;
    private QaAuthTokens? _cachedAdminTokens;
    private QaAuthTokens? _cachedOperatorTokens;

    public TestSettings Settings { get; } = TestSettings.FromEnvironment();
    public SecretMasker Masker { get; } = new();
    public WebhookMockServer? WebhookMock { get; private set; }

    public string BaseUrl { get; private set; } = string.Empty;
    public string GrpcUrl { get; private set; } = string.Empty;
    public string DbConnectionString { get; private set; } = string.Empty;
    public string RabbitHost { get; private set; } = "127.0.0.1";
    public int RabbitPort { get; private set; } = 5672;
    public string RabbitUser { get; private set; } = "orderpulse";
    public string RabbitPassword { get; private set; } = "orderpulse_local_rmq_pwd";

    public OrderDbVerifier DbVerifier { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        Masker.RegisterSecret(Settings.BootstrapAdminPassword);
        Masker.RegisterSecret(Settings.BootstrapOperatorPassword);
        Masker.RegisterSecret(Settings.WebhookSigningSecret);
        Masker.RegisterSecret(TestInternalSecret);

        if (Settings.IsExternalSutMode)
        {
            BaseUrl = Settings.ExternalBaseUrl!.TrimEnd('/');
            GrpcUrl = (Settings.ExternalGrpcUrl ?? "http://127.0.0.1:5001").TrimEnd('/');
            DbConnectionString = Settings.DatabaseConnectionString
                ?? "Host=127.0.0.1;Port=5432;Database=orderpulse;Username=orderpulse;Password=orderpulse_local_dev_pwd";
            RabbitHost = Settings.RabbitMqHost;
            RabbitPort = Settings.RabbitMqPort;
            RabbitUser = Settings.RabbitMqUser;
            RabbitPassword = Settings.RabbitMqPassword;
        }
        else
        {
            var dockerEndpoint = ResolveDockerEndpoint();
            var pgBuilder = new PostgreSqlBuilder("postgres:16-alpine")
                .WithDatabase("orderpulse")
                .WithUsername("orderpulse")
                .WithPassword("orderpulse_tc_pwd");

            var rmqBuilder = new RabbitMqBuilder("rabbitmq:3.13-management-alpine")
                .WithUsername("orderpulse")
                .WithPassword("orderpulse_tc_rmq_pwd");

            if (!string.IsNullOrWhiteSpace(dockerEndpoint))
            {
                pgBuilder = pgBuilder.WithDockerEndpoint(dockerEndpoint);
                rmqBuilder = rmqBuilder.WithDockerEndpoint(dockerEndpoint);
            }

            _postgresContainer = pgBuilder.Build();
            _rabbitContainer = rmqBuilder.Build();

            await Task.WhenAll(_postgresContainer.StartAsync(), _rabbitContainer.StartAsync());

            WebhookMock = new WebhookMockServer(Masker);

            var http1Port = ReserveFreeLoopbackPort();
            var http2Port = ReserveFreeLoopbackPort();

            DbConnectionString = _postgresContainer.GetConnectionString();
            RabbitHost = _rabbitContainer.Hostname;
            RabbitPort = _rabbitContainer.GetMappedPublicPort(5672);
            RabbitUser = "orderpulse";
            RabbitPassword = "orderpulse_tc_rmq_pwd";

            BaseUrl = $"http://127.0.0.1:{http1Port}";
            GrpcUrl = $"http://127.0.0.1:{http2Port}";

            var overrides = new Dictionary<string, string?>
            {
                ["OrderPulsePorts:BindAnyIp"] = "false",
                ["OrderPulsePorts:Http1"] = http1Port.ToString(),
                ["OrderPulsePorts:Http2"] = http2Port.ToString(),
                ["ConnectionStrings:Postgres"] = DbConnectionString,
                ["RabbitMq:Host"] = RabbitHost,
                ["RabbitMq:Port"] = RabbitPort.ToString(),
                ["RabbitMq:UserName"] = RabbitUser,
                ["RabbitMq:Password"] = RabbitPassword,
                ["RabbitMq:VirtualHost"] = "/",
                ["Jwt:Issuer"] = "OrderPulse",
                ["Jwt:Audience"] = "OrderPulse.Clients",
                ["Jwt:SecretKey"] = "testcontainers-jwt-signing-key-with-over-32-bytes!",
                ["Security:BcryptWorkFactor"] = "4",
                ["Security:InternalApiSecret"] = TestInternalSecret,
                ["Database:AutoMigrate"] = "true",
                ["Database:SeedDemoCatalog"] = "false",
                ["Fulfillment:EmbeddedConsumer"] = "true",
                ["Fulfillment:StepDelayMs"] = "0",
                ["Fulfillment:InternalApiBaseUrl"] = BaseUrl,
                ["Webhooks:TargetUrl"] = WebhookMock.TargetUrl,
                ["Webhooks:SigningSecret"] = Settings.WebhookSigningSecret,
                ["Webhooks:MaxRetries"] = "3",
                ["Webhooks:InitialRetryDelayMs"] = "40",
                ["BOOTSTRAP_ADMIN_EMAIL"] = Settings.BootstrapAdminEmail,
                ["BOOTSTRAP_ADMIN_PASSWORD"] = Settings.BootstrapAdminPassword,
                ["BOOTSTRAP_OPERATOR_EMAIL"] = Settings.BootstrapOperatorEmail,
                ["BOOTSTRAP_OPERATOR_PASSWORD"] = Settings.BootstrapOperatorPassword
            };

            Masker.RegisterSecret(RabbitPassword);
            Masker.RegisterSecret("orderpulse_tc_pwd");
            Masker.RegisterSecret("testcontainers-jwt-signing-key-with-over-32-bytes!");

            var apiContentRoot = LocateApiContentRoot();
            var webAppOpts = new WebApplicationOptions
            {
                Args = Array.Empty<string>(),
                EnvironmentName = "Testing",
                ContentRootPath = apiContentRoot,
                WebRootPath = Path.Combine(apiContentRoot, "wwwroot")
            };

            _app = OrderPulseAppFactory.CreateApplication(
                Array.Empty<string>(),
                builder =>
                {
                    builder.Configuration.AddInMemoryCollection(overrides);
                },
                webAppOpts);

            await OrderPulseAppFactory.InitializeDatabaseAsync(_app);
            await _app.StartAsync();
        }

        _sharedHttpClient = new HttpClient
        {
            BaseAddress = new Uri(BaseUrl),
            Timeout = TimeSpan.FromSeconds(15)
        };

        DbVerifier = new OrderDbVerifier(DbConnectionString);
    }

    public OrderPulseApiClient CreateApiClient()
    {
        var requester = new ResilientHttpRequester(_sharedHttpClient!, Masker, maxRetries: 2, initialBackoffMs: 40);
        return new OrderPulseApiClient(requester);
    }

    public InventoryGrpcClient CreateGrpcClient(string? accessToken = null) =>
        new(GrpcUrl, Masker, accessToken);

    public OrderSignalRClient CreateSignalRClient(string accessToken) =>
        new(BaseUrl, accessToken, Masker);

    public RabbitMqInspector CreateRabbitMqInspector() =>
        new(RabbitHost, RabbitPort, RabbitUser, RabbitPassword);

    public SeededDataGenerator CreateDataGenerator(string testScope) =>
        new(Settings.GlobalSeed, testScope);

    public async Task<QaAuthTokens> LoginAsAdminAsync()
    {
        _cachedAdminTokens ??= await CreateApiClient().LoginAsync(
            new QaLoginRequest(Settings.BootstrapAdminEmail, Settings.BootstrapAdminPassword));
        return _cachedAdminTokens;
    }

    public async Task<QaAuthTokens> LoginAsOperatorAsync()
    {
        _cachedOperatorTokens ??= await CreateApiClient().LoginAsync(
            new QaLoginRequest(Settings.BootstrapOperatorEmail, Settings.BootstrapOperatorPassword));
        return _cachedOperatorTokens;
    }

    public async Task<(QaUserProfile User, QaAuthTokens Tokens, OrderPulseApiClient Client)> RegisterAndLoginCustomerAsync(string testScope)
    {
        var gen = CreateDataGenerator(testScope);
        var creds = gen.NextUserCredentials();
        var anon = CreateApiClient();
        var profile = await anon.RegisterAsync(creds);
        var tokens = await anon.LoginAsync(new QaLoginRequest(creds.Email, creds.Password));
        return (profile, tokens, anon.WithToken(tokens.AccessToken));
    }

    public async Task<MigrationReversibilityReport> VerifyMigrationReversibilityOnIsolatedDbAsync()
    {
        var scratchDbName = $"orderpulse_mig_{Guid.NewGuid():N}";
        var adminBuilder = new NpgsqlConnectionStringBuilder(DbConnectionString)
        {
            Database = "postgres"
        };

        await using (var adminConn = new NpgsqlConnection(adminBuilder.ConnectionString))
        {
            await adminConn.OpenAsync();
            await using var createCmd = new NpgsqlCommand($"CREATE DATABASE \"{scratchDbName}\";", adminConn);
            await createCmd.ExecuteNonQueryAsync();
        }

        var scratchBuilder = new NpgsqlConnectionStringBuilder(DbConnectionString)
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

    private static string? ResolveDockerEndpoint()
    {
        var explicitHost = Environment.GetEnvironmentVariable("DOCKER_HOST");
        if (!string.IsNullOrWhiteSpace(explicitHost))
        {
            return explicitHost;
        }

        if (OperatingSystem.IsWindows())
        {
            try
            {
                var pipes = Directory.GetFiles(@"\\.\pipe\");
                var hasDefault = pipes.Any(p => p.EndsWith(@"\docker_engine", StringComparison.OrdinalIgnoreCase));
                if (!hasDefault && pipes.Any(p => p.EndsWith(@"\dockerDesktopLinuxEngine", StringComparison.OrdinalIgnoreCase)))
                {
                    return "npipe://./pipe/dockerDesktopLinuxEngine";
                }
            }
            catch
            {
                // Ignore pipe enumeration issues and use Testcontainers default detection.
            }
        }

        return null;
    }

    private static string LocateApiContentRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "OrderPulse.sln")))
        {
            dir = dir.Parent;
        }

        if (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "OrderPulse.Api");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        return AppContext.BaseDirectory;
    }

    private static int ReserveFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public async Task DisposeAsync()
    {
        _sharedHttpClient?.Dispose();

        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        WebhookMock?.Dispose();

        if (_rabbitContainer is not null)
        {
            await _rabbitContainer.DisposeAsync();
        }

        if (_postgresContainer is not null)
        {
            await _postgresContainer.DisposeAsync();
        }
    }
}
