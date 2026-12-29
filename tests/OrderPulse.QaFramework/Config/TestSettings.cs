namespace OrderPulse.QaFramework.Config;

public sealed record TestSettings
{
    public string? ExternalBaseUrl { get; init; }
    public string? ExternalGrpcUrl { get; init; }
    public string? DatabaseConnectionString { get; init; }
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

        var seedRaw = get("TEST_SEED");
        var seed = int.TryParse(seedRaw, out var parsedSeed)
            ? parsedSeed
            : (long.TryParse(seedRaw, out var longSeed) ? unchecked((int)(longSeed ^ (longSeed >> 32))) : 20261226);

        var rmqPort = int.TryParse(get("TEST_RABBITMQ_PORT") ?? get("RABBITMQ_AMQP_PORT"), out var parsedPort)
            ? parsedPort
            : 5672;

        var headedRaw = get("PW_HEADED");
        var headed = string.Equals(headedRaw, "1", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(headedRaw, "true", StringComparison.OrdinalIgnoreCase);

        var tracesDir = get("PLAYWRIGHT_TRACES_DIR");

        return new TestSettings
        {
            ExternalBaseUrl = NullIfBlank(get("TEST_BASE_URL")),
            ExternalGrpcUrl = NullIfBlank(get("TEST_GRPC_URL")),
            DatabaseConnectionString = NullIfBlank(get("TEST_DB_CONNECTION")),
            RabbitMqHost = NullIfBlank(get("TEST_RABBITMQ_HOST")) ?? "127.0.0.1",
            RabbitMqPort = rmqPort,
            RabbitMqUser = NullIfBlank(get("TEST_RABBITMQ_USER") ?? get("RABBITMQ_USER")) ?? "orderpulse",
            RabbitMqPassword = NullIfBlank(get("TEST_RABBITMQ_PASSWORD") ?? get("RABBITMQ_PASSWORD")) ?? "orderpulse_local_rmq_pwd",
            WebhookSigningSecret = NullIfBlank(get("TEST_WEBHOOK_SECRET") ?? get("WEBHOOKS__SIGNINGSECRET")) ?? "test-webhook-signing-secret-2026!",
            BootstrapAdminEmail = NullIfBlank(get("BOOTSTRAP_ADMIN_EMAIL")) ?? "admin@orderpulse.local",
            BootstrapAdminPassword = NullIfBlank(get("BOOTSTRAP_ADMIN_PASSWORD")) ?? "AdminLocal!2026#Secure",
            BootstrapOperatorEmail = NullIfBlank(get("BOOTSTRAP_OPERATOR_EMAIL")) ?? "operator@orderpulse.local",
            BootstrapOperatorPassword = NullIfBlank(get("BOOTSTRAP_OPERATOR_PASSWORD")) ?? "OperatorLocal!2026#Secure",
            GlobalSeed = seed,
            PlaywrightHeaded = headed,
            PlaywrightTracesDirectory = string.IsNullOrWhiteSpace(tracesDir)
                ? Path.GetFullPath("playwright-traces")
                : Path.GetFullPath(tracesDir)
        };
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
