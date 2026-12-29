using System.Text;
using OrderPulse.Fulfillment.Options;

namespace OrderPulse.Api.Configuration;

public sealed class JwtOptions
{
    public const string SectionName = "Jwt";

    public string Issuer { get; set; } = "OrderPulse";
    public string Audience { get; set; } = "OrderPulse.Clients";
    public string SecretKey { get; set; } = string.Empty;
    public int AccessTokenMinutes { get; set; } = 30;
    public int RefreshTokenDays { get; set; } = 7;
}

public sealed class SecurityOptions
{
    public const string SectionName = "Security";

    public int BcryptWorkFactor { get; set; } = 6;
    public string InternalApiSecret { get; set; } = string.Empty;
}

public sealed class DatabaseOptions
{
    public const string SectionName = "Database";

    public bool AutoMigrate { get; set; }
    public bool SeedDemoCatalog { get; set; }
}

public static class ProductionStartupGuard
{
    private static readonly string[] ForbiddenPlaceholderMarkers =
    {
        "dev-only",
        "placeholder",
        "changeme",
        "default-secret",
        "replace-me"
    };

    public static void Validate(
        IHostEnvironment environment,
        JwtOptions jwt,
        SecurityOptions security,
        WebhookOptions webhooks)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(jwt);
        ArgumentNullException.ThrowIfNull(security);
        ArgumentNullException.ThrowIfNull(webhooks);

        if (!environment.IsProduction())
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(jwt.SecretKey) ||
            Encoding.UTF8.GetByteCount(jwt.SecretKey) < 32 ||
            ContainsForbiddenPlaceholder(jwt.SecretKey))
        {
            throw new InvalidOperationException(
                "Production security check failed: Jwt:SecretKey must be at least 32 UTF-8 bytes and must not contain a placeholder.");
        }

        if (security.BcryptWorkFactor < 10)
        {
            throw new InvalidOperationException(
                "Production security check failed: Security:BcryptWorkFactor must be >= 10 in Production.");
        }

        if (string.IsNullOrWhiteSpace(security.InternalApiSecret) ||
            security.InternalApiSecret.Length < 16 ||
            ContainsForbiddenPlaceholder(security.InternalApiSecret))
        {
            throw new InvalidOperationException(
                "Production security check failed: Security:InternalApiSecret must be at least 16 characters and must not contain a placeholder.");
        }

        if (!string.IsNullOrWhiteSpace(webhooks.TargetUrl) &&
            (string.IsNullOrWhiteSpace(webhooks.SigningSecret) || ContainsForbiddenPlaceholder(webhooks.SigningSecret)))
        {
            throw new InvalidOperationException(
                "Production security check failed: Webhooks:SigningSecret must be configured when Webhooks:TargetUrl is set.");
        }
    }

    private static bool ContainsForbiddenPlaceholder(string value)
    {
        foreach (var marker in ForbiddenPlaceholderMarkers)
        {
            if (value.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
