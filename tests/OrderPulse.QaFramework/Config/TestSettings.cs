namespace OrderPulse.QaFramework.Config;

public sealed record TestSettings
{
    public string? ExternalBaseUrl { get; init; }
    public string? ExternalGrpcUrl { get; init; }
    public string DatabaseConnectionString { get; init; } = LocalDatabase(5438);
    public string RabbitMqHost { get; init; } = "127.0.0.1";
    public int RabbitMqPort { get; init; } = 5672;
    public string RabbitMqUser { get; init; } = "orderpulse";
    public string RabbitMqPassword { get; init; } = "orderpulse_local_rmq_pwd";
    public string WebhookSigningSecret { get; init; } = "test-webhook-signing-secret-2026!";
    public string BootstrapAdminEmail { get; init; } = "admin@orderpulse.local";
    public string BootstrapAdminPassword { get; init; } = "AdminLocal!2026#Secure";
    public string BootstrapOperatorEmail { get; init; } = "operator@orderpulse.local";
    public string BootstrapOperatorPassword { get; init; } = "OperatorLocal!2026#Secure";
    public int GlobalSeed { get; init; } = 20261226;
    public bool PlaywrightHeaded { get; init; }
    public string PlaywrightTracesDirectory { get; init; } = Path.GetFullPath("playwright-traces");

    public bool IsExternalSutMode => !string.IsNullOrWhiteSpace(ExternalBaseUrl);

    public static TestSettings FromEnvironment(Func<string, string?>? envReader = null)
    {
        var get = envReader ?? Environment.GetEnvironmentVariable;
        var defaults = new TestSettings();

        var seedRaw = get("TEST_SEED");
        var seed = int.TryParse(seedRaw, out var parsedSeed)
            ? parsedSeed
            : (long.TryParse(seedRaw, out var longSeed) ? unchecked((int)(longSeed ^ (longSeed >> 32))) : defaults.GlobalSeed);

        var rabbitPort = NullIfBlank(get("TEST_RABBITMQ_PORT")) ?? NullIfBlank(get("RABBITMQ_AMQP_PORT"));
        var pgPort = NullIfBlank(get("POSTGRES_PORT"));
        var dbConnection = NullIfBlank(get("TEST_DB_CONNECTION"))
            ?? (pgPort is null ? defaults.DatabaseConnectionString : LocalDatabase(ReadPort(pgPort, "PostgreSQL")));

        var headedRaw = get("PW_HEADED");
        var headed = string.Equals(headedRaw, "1", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(headedRaw, "true", StringComparison.OrdinalIgnoreCase);

        var tracesDir = get("PLAYWRIGHT_TRACES_DIR");

        return defaults with
        {
            ExternalBaseUrl = ReadEndpoint("TEST_BASE_URL", get("TEST_BASE_URL")),
            ExternalGrpcUrl = ReadEndpoint("TEST_GRPC_URL", get("TEST_GRPC_URL")),
            DatabaseConnectionString = dbConnection,
            RabbitMqHost = NullIfBlank(get("TEST_RABBITMQ_HOST")) ?? defaults.RabbitMqHost,
            RabbitMqPort = rabbitPort is null ? defaults.RabbitMqPort : ReadPort(rabbitPort, "RabbitMQ"),
            RabbitMqUser = NullIfBlank(get("TEST_RABBITMQ_USER")) ?? NullIfBlank(get("RABBITMQ_USER")) ?? defaults.RabbitMqUser,
            RabbitMqPassword = NullIfBlank(get("TEST_RABBITMQ_PASSWORD")) ?? NullIfBlank(get("RABBITMQ_PASSWORD")) ?? defaults.RabbitMqPassword,
            WebhookSigningSecret = NullIfBlank(get("TEST_WEBHOOK_SECRET")) ?? NullIfBlank(get("WEBHOOKS__SIGNINGSECRET")) ?? defaults.WebhookSigningSecret,
            BootstrapAdminEmail = NullIfBlank(get("BOOTSTRAP_ADMIN_EMAIL")) ?? defaults.BootstrapAdminEmail,
            BootstrapAdminPassword = NullIfBlank(get("BOOTSTRAP_ADMIN_PASSWORD")) ?? defaults.BootstrapAdminPassword,
            BootstrapOperatorEmail = NullIfBlank(get("BOOTSTRAP_OPERATOR_EMAIL")) ?? defaults.BootstrapOperatorEmail,
            BootstrapOperatorPassword = NullIfBlank(get("BOOTSTRAP_OPERATOR_PASSWORD")) ?? defaults.BootstrapOperatorPassword,
            GlobalSeed = seed,
            PlaywrightHeaded = headed,
            PlaywrightTracesDirectory = string.IsNullOrWhiteSpace(tracesDir)
                ? defaults.PlaywrightTracesDirectory
                : Path.GetFullPath(tracesDir)
        };
    }

    private static string LocalDatabase(int port) =>
        $"Host=127.0.0.1;Port={port};Database=orderpulse;Username=orderpulse;Password=orderpulse_local_dev_pwd";

    private static int ReadPort(string value, string service) =>
        int.TryParse(value, out var port) && port is >= 1 and <= 65535
            ? port
            : throw new ArgumentException($"{service} port must be an integer between 1 and 65535.");

    private static string? ReadEndpoint(string name, string? value)
    {
        var endpoint = NullIfBlank(value);
        if (endpoint is null)
        {
            return null;
        }

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
        {
            throw new ArgumentException($"{name} must be an HTTP(S) URL without credentials, query or fragment.");
        }

        return endpoint.TrimEnd('/');
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
