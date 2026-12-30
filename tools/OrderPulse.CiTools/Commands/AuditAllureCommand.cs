using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace OrderPulse.CiTools.Commands;

public static partial class AuditAllureCommand
{
    private static readonly string[] KnownFallbackSecrets =
    {
        "AdminLocal!2026#Secure",
        "OperatorLocal!2026#Secure",
        "dev-only-jwt-signing-key-at-least-32-bytes-long-2026!",
        "dev-only-internal-realtime-secret-2026!",
        "dev-only-webhook-hmac-secret-2026!",
        "test-webhook-signing-secret-2026!"
    };

    public static int Execute(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: audit-allure <allure-results-dir> [--secret-env ENV_NAME]...");
            return 1;
        }

        var dir = Path.GetFullPath(args[0]);
        if (!Directory.Exists(dir))
        {
            Console.Error.WriteLine($"[audit-allure] FAIL: Directory '{dir}' does not exist.");
            return 1;
        }

        var files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories);
        if (files.Length == 0)
        {
            Console.Error.WriteLine($"[audit-allure] FAIL: Directory '{dir}' is empty (0 result files).");
            return 1;
        }

        var dynamicSecrets = new HashSet<string>(KnownFallbackSecrets, StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--secret-env", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                var envValue = Environment.GetEnvironmentVariable(args[++i]);
                if (!string.IsNullOrWhiteSpace(envValue) && envValue.Trim().Length >= 4)
                {
                    dynamicSecrets.Add(envValue.Trim());
                }
            }
        }

        var leaks = new List<string>();
        foreach (var file in files)
        {
            var ext = Path.GetExtension(file).ToLowerInvariant();
            if (ext == ".zip")
            {
                ScanZipArchive(file, dynamicSecrets, leaks);
                continue;
            }

            if (ext is ".png" or ".jpg" or ".jpeg" or ".webp" or ".ico")
            {
                continue;
            }

            ScanTextContent(Path.GetFileName(file), File.ReadAllText(file), dynamicSecrets, leaks);
        }

        if (leaks.Count > 0)
        {
            Console.Error.WriteLine($"[audit-allure] FAIL: Detected {leaks.Count} secret leak(s) in '{dir}':");
            foreach (var leak in leaks)
            {
                Console.Error.WriteLine($"  - {leak}");
            }

            return 1;
        }

        Console.WriteLine($"[audit-allure] PASS: Scanned {files.Length} file(s) in '{dir}' — 0 secret leaks.");
        return 0;
    }

    private static void ScanZipArchive(string zipPath, HashSet<string> secrets, List<string> leaks)
    {
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            foreach (var entry in archive.Entries)
            {
                var ext = Path.GetExtension(entry.Name).ToLowerInvariant();
                if (ext is ".png" or ".jpg" or ".jpeg" or ".webp")
                {
                    continue;
                }

                using var reader = new StreamReader(entry.Open(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                ScanTextContent($"{Path.GetFileName(zipPath)}::{entry.FullName}", reader.ReadToEnd(), secrets, leaks);
            }
        }
        catch (InvalidDataException)
        {
            leaks.Add($"{Path.GetFileName(zipPath)}: Corrupted or unreadable ZIP attachment.");
        }
    }

    private static void ScanTextContent(string sourceLabel, string text, HashSet<string> secrets, List<string> leaks)
    {
        if (JwtPattern().IsMatch(text))
        {
            leaks.Add($"{sourceLabel}: Raw JWT token (eyJ...) detected.");
        }

        if (UnmaskedAccessTokenQueryPattern().IsMatch(text))
        {
            leaks.Add($"{sourceLabel}: Unmasked SignalR/URL query access_token detected.");
        }

        if (UnmaskedHmacSignaturePattern().IsMatch(text))
        {
            leaks.Add($"{sourceLabel}: Unmasked HMAC sha256=<64-hex> signature detected.");
        }

        if (UnmaskedBearerPattern().IsMatch(text))
        {
            leaks.Add($"{sourceLabel}: Unmasked Authorization Bearer/Basic credential detected.");
        }

        if (UnmaskedUrlUserInfoPattern().IsMatch(text))
        {
            leaks.Add($"{sourceLabel}: Unmasked URL embedded password detected.");
        }

        foreach (var secret in secrets)
        {
            if (text.Contains(secret, StringComparison.Ordinal))
            {
                leaks.Add($"{sourceLabel}: Known/registered secret value leaked (len={secret.Length}).");
            }
        }
    }

    [GeneratedRegex(@"(?<![A-Za-z0-9_-])eyJ[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]{5,}(?![A-Za-z0-9_-])", RegexOptions.Compiled)]
    private static partial Regex JwtPattern();

    [GeneratedRegex(@"(?i)[?&]access_token=(?!\*\*\*REDACTED\*\*\*)[^&#\s""']+", RegexOptions.Compiled)]
    private static partial Regex UnmaskedAccessTokenQueryPattern();

    [GeneratedRegex(@"(?i)sha256=[0-9a-f]{64}", RegexOptions.Compiled)]
    private static partial Regex UnmaskedHmacSignaturePattern();

    [GeneratedRegex(@"(?i)\b(Bearer|Basic)\s+(?!\*\*\*REDACTED\*\*\*)[A-Za-z0-9._~+/=-]{8,}", RegexOptions.Compiled)]
    private static partial Regex UnmaskedBearerPattern();

    [GeneratedRegex(@"(?i)\b(?:https?|amqp|amqps|postgres|postgresql)://[^:/\s@]+:(?!\*\*\*REDACTED\*\*\*)[^@\s/]+@", RegexOptions.Compiled)]
    private static partial Regex UnmaskedUrlUserInfoPattern();
}
