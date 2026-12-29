namespace OrderPulse.Fulfillment.Options;

public sealed class RabbitMqOptions
{
    public const string SectionName = "RabbitMq";

    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 5672;
    public string UserName { get; set; } = "guest";
    public string Password { get; set; } = "guest";
    public string VirtualHost { get; set; } = "/";
}

public sealed class WebhookOptions
{
    public const string SectionName = "Webhooks";

    public string? TargetUrl { get; set; }
    public string SigningSecret { get; set; } = string.Empty;
    public int MaxRetries { get; set; } = 3;
    public int InitialRetryDelayMs { get; set; } = 100;
}

public sealed class FulfillmentOptions
{
    public const string SectionName = "Fulfillment";

    public bool EmbeddedConsumer { get; set; }
    public int StepDelayMs { get; set; }
    public string InternalApiBaseUrl { get; set; } = "http://127.0.0.1:5000";
    public string InternalApiSecret { get; set; } = string.Empty;
}
