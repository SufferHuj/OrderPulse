using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Npgsql;
using OrderPulse.Api;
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

public sealed class OrderPulseEnvironmentFixture : IAsyncLifetime
{
    public const string CollectionName = "OrderPulseIntegration";

    private const string TestInternalSecret = "test-harness-internal-realtime-secret-2026!";

    private PostgreSqlContainer? _postgresContainer;
    private RabbitMqContainer? _rabbitContainer;
    private WebApplication? _app;
    private bool _disposed;
    private HttpClient? _sharedHttpClient;
    private QaAuthTokens? _cachedAdminTokens;
    private QaAuthTokens? _cachedOperatorTokens;

    public TestSettings Settings { get; } = TestSettings.FromEnvironment();
    public SecretMasker Masker { get; } = new();
    public WebhookMockServer? WebhookMock { get; private set; }

    public string BaseUrl { get; private set; } = string.Empty;
    public string GrpcUrl { get; private set; } = string.Empty;
    public string DbConnectionString { get; private set; } = string.Empty;
    private string RabbitHost { get; set; } = string.Empty;
    private int RabbitPort { get; set; }
    private string RabbitUser { get; set; } = string.Empty;
    private string RabbitPassword { get; set; } = string.Empty;

    public OrderDbVerifier DbVerifier { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        Masker.RegisterSecret(Settings.BootstrapAdminPassword);
        Masker.RegisterSecret(Settings.BootstrapOperatorPassword);
        Masker.RegisterSecret(Settings.WebhookSigningSecret);
        Masker.RegisterSecret(TestInternalSecret);

        try
        {
            if (Settings.IsExternalSutMode)
            {
                ConfigureExternalEnvironment();
            }
            else
            {
                await StartEmbeddedEnvironmentAsync();
            }

            Masker.RegisterSecret(RabbitPassword);
            Masker.RegisterSecret(new NpgsqlConnectionStringBuilder(DbConnectionString).Password);
            _sharedHttpClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                BaseAddress = new Uri(BaseUrl),
                Timeout = TimeSpan.FromSeconds(15)
            };

            DbVerifier = new OrderDbVerifier(DbConnectionString);
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    private void ConfigureExternalEnvironment()
    {
        BaseUrl = Settings.ExternalBaseUrl!;
        GrpcUrl = Settings.ExternalGrpcUrl ?? "http://127.0.0.1:5001";
        DbConnectionString = Settings.DatabaseConnectionString;
        RabbitHost = Settings.RabbitMqHost;
        RabbitPort = Settings.RabbitMqPort;
        RabbitUser = Settings.RabbitMqUser;
        RabbitPassword = Settings.RabbitMqPassword;
    }

    private async Task StartEmbeddedEnvironmentAsync()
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
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        // Reverse startup order, including when initialization or StopAsync fails.
        await using var postgres = _postgresContainer;
        await using var rabbit = _rabbitContainer;
        using var webhook = WebhookMock;
        await using var app = _app;
        _sharedHttpClient?.Dispose();

        if (app is not null)
        {
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await app.StopAsync(shutdown.Token);
        }
    }
}
