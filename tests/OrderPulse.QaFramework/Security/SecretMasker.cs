using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OrderPulse.QaFramework.Security;

public sealed partial class SecretMasker
{
    public const string MaskPlaceholder = "***REDACTED***";

    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };

    private static readonly HashSet<string> SafeJsonKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "token_type",
        "expires_in"
    };

    private static readonly string[] SensitiveKeyMarkers =
    {
        "password",
        "passwd",
        "secret",
        "token",
        "authorization",
        "cookie",
        "set_cookie",
        "set-cookie",
        "api_key",
        "apikey",
        "api-key",
        "signature",
        "private_key",
        "private-key",
        "jwt"
    };

    private static readonly Regex JwtRegex = CreateJwtRegex();
    private static readonly Regex AuthSchemeRegex = CreateAuthSchemeRegex();
    private static readonly Regex HmacSignatureRegex = CreateHmacSignatureRegex();
    private static readonly Regex UrlUserInfoRegex = CreateUrlUserInfoRegex();
    private static readonly Regex QuerySecretRegex = CreateQuerySecretRegex();
    private static readonly Regex InlineKeyValueRegex = CreateInlineKeyValueRegex();

    private readonly ConcurrentDictionary<string, byte> _registeredSecrets = new(StringComparer.Ordinal);

    public SecretMasker(IEnumerable<string?>? initialSecrets = null)
    {
        if (initialSecrets is not null)
        {
            foreach (var secret in initialSecrets)
            {
                RegisterSecret(secret);
            }
        }
    }

    public void RegisterSecret(string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret))
        {
            return;
        }

        var trimmed = secret.Trim();
        if (trimmed.Length >= 4 && !string.Equals(trimmed, MaskPlaceholder, StringComparison.Ordinal))
        {
            _registeredSecrets.TryAdd(trimmed, 0);

            var urlEncoded = Uri.EscapeDataString(trimmed);
            if (!string.Equals(urlEncoded, trimmed, StringComparison.Ordinal))
            {
                _registeredSecrets.TryAdd(urlEncoded, 0);
            }
        }
    }

    public static bool IsSensitiveKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        if (SafeJsonKeys.Contains(key))
        {
            return false;
        }

        foreach (var marker in SensitiveKeyMarkers)
        {
            if (key.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public string MaskText(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input ?? string.Empty;
        }

        var result = input;

        foreach (var secret in _registeredSecrets.Keys.OrderByDescending(s => s.Length))
        {
            result = result.Replace(secret, MaskPlaceholder, StringComparison.Ordinal);
        }

        result = JwtRegex.Replace(result, MaskPlaceholder);
        result = AuthSchemeRegex.Replace(result, $"$1 {MaskPlaceholder}");
        result = HmacSignatureRegex.Replace(result, $"sha256={MaskPlaceholder}");
        result = UrlUserInfoRegex.Replace(result, $"$1://$2:{MaskPlaceholder}@");
        result = QuerySecretRegex.Replace(result, $"$1{MaskPlaceholder}");
        result = InlineKeyValueRegex.Replace(result, $"$1$2{MaskPlaceholder}");

        return result;
    }

    public string MaskJsonOrText(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return content ?? string.Empty;
        }

        var masked = MaskBody(content);
        return masked is JsonValue value
            ? value.GetValue<string>()
            : masked.ToJsonString(IndentedJsonOptions);
    }

    internal JsonNode MaskBody(string content)
    {
        var trimmed = content.TrimStart();
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('['))
        {
            return JsonValue.Create(MaskText(content));
        }

        try
        {
            return MaskJsonNode(JsonNode.Parse(content))!;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            // Malformed JSON or duplicate keys cannot be redacted reliably.
            return JsonValue.Create(MaskPlaceholder);
        }
    }

    public JsonNode? MaskJsonNode(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        if (node is JsonObject obj)
        {
            var keys = obj.Select(kvp => kvp.Key).ToList();
            foreach (var key in keys)
            {
                var child = obj[key];
                if (child is null)
                {
                    continue;
                }

                if (IsSensitiveKey(key))
                {
                    obj[key] = MaskPlaceholder;
                }
                else
                {
                    var maskedChild = MaskJsonNode(child);
                    if (!ReferenceEquals(maskedChild, child))
                    {
                        obj[key] = maskedChild;
                    }
                }
            }

            return obj;
        }

        if (node is JsonArray arr)
        {
            for (var i = 0; i < arr.Count; i++)
            {
                var item = arr[i];
                if (item is not null)
                {
                    var maskedItem = MaskJsonNode(item);
                    if (!ReferenceEquals(maskedItem, item))
                    {
                        arr[i] = maskedItem;
                    }
                }
            }

            return arr;
        }

        if (node is JsonValue val && val.TryGetValue<string>(out var strVal))
        {
            return JsonValue.Create(MaskText(strVal));
        }

        return node;
    }

    public Dictionary<string, string> MaskHeaders(IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers)
    {
        var masked = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, values) in headers)
        {
            var joined = string.Join(", ", values);
            masked[key] = IsSensitiveKey(key) ? MaskPlaceholder : MaskText(joined);
        }

        return masked;
    }

    public string MaskException(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return MaskText($"{exception.GetType().Name}: {exception.Message}");
    }

    [GeneratedRegex(@"(?<![A-Za-z0-9_-])eyJ[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]{5,}(?![A-Za-z0-9_-])", RegexOptions.Compiled)]
    private static partial Regex CreateJwtRegex();

    [GeneratedRegex(@"(?i)\b(Bearer|Basic)\s+([A-Za-z0-9._~+/=-]+)", RegexOptions.Compiled)]
    private static partial Regex CreateAuthSchemeRegex();

    [GeneratedRegex(@"(?i)sha256=[0-9a-f]{64}", RegexOptions.Compiled)]
    private static partial Regex CreateHmacSignatureRegex();

    [GeneratedRegex(@"(?i)\b(https?|amqp|amqps|postgres|postgresql)://([^:/\s@]+):([^@\s/]+)@", RegexOptions.Compiled)]
    private static partial Regex CreateUrlUserInfoRegex();

    [GeneratedRegex(@"(?i)([?&](?:access_token|refresh_token|id_token|token|password|passwd|secret|api_key|apikey|signature)=)([^&#\s""']+)", RegexOptions.Compiled)]
    private static partial Regex CreateQuerySecretRegex();

    [GeneratedRegex(@"(?i)\b(password|passwd|secret|access_token|refresh_token|api_key|x-internal-secret|x-orderpulse-signature)\s*([=:])\s*([^\s""';,&}]+)", RegexOptions.Compiled)]
    private static partial Regex CreateInlineKeyValueRegex();
}
