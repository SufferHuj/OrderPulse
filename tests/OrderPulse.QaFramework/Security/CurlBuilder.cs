using System.Text;

namespace OrderPulse.QaFramework.Security;

public static class CurlBuilder
{
    public static string BuildMaskedCurl(
        HttpRequestMessage request,
        string? requestBody,
        SecretMasker masker)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(masker);

        var sb = new StringBuilder();
        var method = request.Method.Method.ToUpperInvariant();
        var rawUrl = request.RequestUri?.ToString() ?? string.Empty;
        var maskedUrl = EscapeSingleQuotes(masker.MaskText(rawUrl));

        sb.Append("curl -X ").Append(method).Append(" '").Append(maskedUrl).Append('\'');

        foreach (var (name, value) in masker.MaskHeaders(request.Headers))
        {
            sb.Append(" -H '").Append(EscapeSingleQuotes(name)).Append(": ").Append(EscapeSingleQuotes(value)).Append('\'');
        }

        if (request.Content is not null)
        {
            foreach (var (name, value) in masker.MaskHeaders(request.Content.Headers))
            {
                sb.Append(" -H '").Append(EscapeSingleQuotes(name)).Append(": ").Append(EscapeSingleQuotes(value)).Append('\'');
            }
        }

        if (!string.IsNullOrEmpty(requestBody))
        {
            var maskedBody = masker.MaskJsonOrText(requestBody).Replace("\r\n", "\n", StringComparison.Ordinal);
            sb.Append(" --data-raw '").Append(EscapeSingleQuotes(maskedBody)).Append('\'');
        }

        return sb.ToString();
    }

    private static string EscapeSingleQuotes(string value) =>
        value.Replace("'", "'\"'\"'", StringComparison.Ordinal);
}
