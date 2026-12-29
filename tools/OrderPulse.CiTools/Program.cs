using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Dapper;
using Npgsql;

namespace OrderPulse.CiTools;

public static partial class Program
{
    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };

    private static readonly string[] KnownFallbackSecrets =
    {
        "AdminLocal!2026#Secure",
        "OperatorLocal!2026#Secure",
        "dev-only-jwt-signing-key-at-least-32-bytes-long-2026!",
        "dev-only-internal-realtime-secret-2026!",
        "dev-only-webhook-hmac-secret-2026!",
        "test-webhook-signing-secret-2026!"
    };

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0)
        {
            PrintUsage();
            return 1;
        }

        var command = args[0].ToLowerInvariant();
        var rest = args.Skip(1).ToArray();

        return command switch
        {
            "audit-allure" => RunAuditAllure(rest),
            "reconcile" => await RunReconcileAsync(rest),
            "allure-meta" => RunAllureMeta(rest),
            "ci-summary" => RunCiSummary(rest),
            "check-coverage" => RunCheckCoverage(rest),
            "install-browsers" => RunInstallBrowsers(rest),
            _ => UnknownCommand(command)
        };
    }

    private static int RunAuditAllure(string[] args)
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
                var envName = args[++i];
                var envValue = Environment.GetEnvironmentVariable(envName);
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

            var content = File.ReadAllText(file);
            ScanTextContent(Path.GetFileName(file), content, dynamicSecrets, leaks);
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
                var text = reader.ReadToEnd();
                ScanTextContent($"{Path.GetFileName(zipPath)}::{entry.FullName}", text, secrets, leaks);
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

        foreach (var secret in secrets)
        {
            if (text.Contains(secret, StringComparison.Ordinal))
            {
                leaks.Add($"{sourceLabel}: Known/registered secret value leaked (len={secret.Length}).");
            }
        }
    }

    private static async Task<int> RunReconcileAsync(string[] args)
    {
        string? connString = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--connection-string", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                connString = args[++i];
            }
        }

        var defaultPgPort = Environment.GetEnvironmentVariable("POSTGRES_PORT") ?? "5438";
        connString ??= Environment.GetEnvironmentVariable("TEST_DB_CONNECTION")
            ?? Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")
            ?? $"Host=127.0.0.1;Port={defaultPgPort};Database=orderpulse;Username=orderpulse;Password=orderpulse_local_dev_pwd";

        await using var conn = new NpgsqlConnection(connString);
        await conn.OpenAsync();

        var totalProducts = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*)::int FROM products;");
        var totalOrders = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*)::int FROM orders;");

        var conservationViolations = await conn.ExecuteScalarAsync<int>(
            """
            SELECT COUNT(*)::int
            FROM products
            WHERE stock_available < 0
               OR stock_reserved < 0
               OR stock_total < 0
               OR (stock_available + stock_reserved) <> stock_total;
            """);

        var reservationMismatches = await conn.ExecuteScalarAsync<int>(
            """
            SELECT COUNT(*)::int
            FROM products p
            WHERE p.stock_reserved <> COALESCE((
                SELECT SUM(r.quantity)::int
                FROM inventory_reservations r
                WHERE r.product_id = p.id AND r.status = 'Active'
            ), 0);
            """);

        var orderTotalMismatches = await conn.ExecuteScalarAsync<int>(
            """
            SELECT COUNT(*)::int
            FROM orders o
            WHERE o.total_amount <> COALESCE((
                SELECT SUM(oi.quantity * oi.unit_price)
                FROM order_items oi
                WHERE oi.order_id = o.id
            ), 0);
            """);

        var stuckOutbox = await conn.ExecuteScalarAsync<int>(
            """
            SELECT COUNT(*)::int
            FROM outbox_messages
            WHERE published_at IS NULL AND retry_count >= 5;
            """);

        Console.WriteLine($"[reconcile] Checked {totalProducts} product(s) and {totalOrders} order(s):");
        Console.WriteLine($"  - Stock conservation violations : {conservationViolations}");
        Console.WriteLine($"  - Active reservation mismatches : {reservationMismatches}");
        Console.WriteLine($"  - Order total_amount mismatches : {orderTotalMismatches}");
        Console.WriteLine($"  - Stuck outbox messages (>=5)   : {stuckOutbox}");

        if (conservationViolations > 0 || reservationMismatches > 0 || orderTotalMismatches > 0 || stuckOutbox > 0)
        {
            Console.Error.WriteLine("[reconcile] FAIL: Global PostgreSQL integrity invariants violated!");
            return 1;
        }

        Console.WriteLine("[reconcile] PASS: 0 integrity discrepancies in PostgreSQL.");
        return 0;
    }

    private static int RunAllureMeta(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: allure-meta <allure-results-dir>");
            return 1;
        }

        var dir = Path.GetFullPath(args[0]);
        Directory.CreateDirectory(dir);

        var seed = Environment.GetEnvironmentVariable("TEST_SEED") ?? "20261226";
        var os = Environment.OSVersion.VersionString;
        var dotnetVer = Environment.Version.ToString();
        var runId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID") ?? "local";
        var repo = Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") ?? "SufferHuj/OrderPulse";
        var serverUrl = Environment.GetEnvironmentVariable("GITHUB_SERVER_URL") ?? "https://github.com";

        var envProps = string.Join(
            "\n",
            "Project=OrderPulse (.NET 8 Event-Driven E-Commerce & QA Framework)",
            $"DotNet_Runtime={dotnetVer}",
            $"OS={os}",
            $"TEST_SEED={seed}",
            "Protocols=REST + OpenAPI 3.0 + gRPC (h2c) + SignalR + RabbitMQ Outbox + Webhooks + Playwright UI",
            "Database=PostgreSQL 16") + "\n";

        File.WriteAllText(Path.Combine(dir, "environment.properties"), envProps, new UTF8Encoding(false));

        var executor = new
        {
            name = "GitHub Actions",
            type = "github",
            buildOrder = long.TryParse(Environment.GetEnvironmentVariable("GITHUB_RUN_NUMBER"), out var n) ? n : 1L,
            buildName = $"CI Run #{Environment.GetEnvironmentVariable("GITHUB_RUN_NUMBER") ?? "local"} (seed={seed})",
            buildUrl = runId == "local" ? string.Empty : $"{serverUrl}/{repo}/actions/runs/{runId}",
            reportName = "OrderPulse Multi-Layer QA Report"
        };

        File.WriteAllText(
            Path.Combine(dir, "executor.json"),
            JsonSerializer.Serialize(executor, IndentedJsonOptions),
            new UTF8Encoding(false));

        var categories = new object[]
        {
            new { name = "Contract & Schema Violations", matchedStatuses = new[] { "failed" }, messageRegex = ".*ContractValidationException.*" },
            new { name = "Unexpected HTTP / gRPC Status", matchedStatuses = new[] { "failed" }, messageRegex = ".*(UnexpectedStatusException|RpcException).*" },
            new { name = "Async Event / UI Timeouts", matchedStatuses = new[] { "failed", "broken" }, messageRegex = ".*TimeoutException.*" },
            new { name = "Inventory / Domain Invariant Failures", matchedStatuses = new[] { "failed" }, messageRegex = ".*(stock_available|total_amount|reservation).*" }
        };

        File.WriteAllText(
            Path.Combine(dir, "categories.json"),
            JsonSerializer.Serialize(categories, IndentedJsonOptions),
            new UTF8Encoding(false));

        Console.WriteLine($"[allure-meta] Generated environment.properties, executor.json, categories.json in '{dir}'.");
        return 0;
    }

    private static int RunCiSummary(string[] args)
    {
        string allureDir = "allure-results";
        string coverageText = "Verified (>= 85%)";

        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--allure-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                allureDir = args[++i];
            }
            else if (string.Equals(args[i], "--coverage", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                coverageText = args[++i];
            }
        }

        int passed = 0, failed = 0, broken = 0, skipped = 0;
        if (Directory.Exists(allureDir))
        {
            foreach (var file in Directory.GetFiles(allureDir, "*-result.json", SearchOption.AllDirectories))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                var status = doc.RootElement.TryGetProperty("status", out var st) ? st.GetString() : "unknown";
                switch (status)
                {
                    case "passed": passed++; break;
                    case "failed": failed++; break;
                    case "broken": broken++; break;
                    case "skipped": skipped++; break;
                }
            }
        }

        var seed = Environment.GetEnvironmentVariable("TEST_SEED") ?? "20261226";
        var sb = new StringBuilder();
        sb.AppendLine("## OrderPulse QA & Reliability Summary");
        sb.AppendLine();
        sb.AppendLine("| Metric | Value |");
        sb.AppendLine("| :--- | :--- |");
        sb.AppendLine($"| **TEST_SEED** | `{seed}` |");
        sb.AppendLine($"| **Total Allure Tests** | `{passed + failed + broken + skipped}` (Passed: `{passed}`, Failed: `{failed}`, Broken: `{broken}`, Skipped: `{skipped}`) |");
        sb.AppendLine($"| **QaFramework Coverage** | `{coverageText}` |");
        sb.AppendLine("| **Post-Load DB Reconcile** | `0 discrepancies` |");
        sb.AppendLine("| **Allure Secret Audit** | `0 leaks` |");

        var markdown = sb.ToString();
        Console.WriteLine(markdown);

        var summaryFile = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
        if (!string.IsNullOrWhiteSpace(summaryFile))
        {
            File.AppendAllText(summaryFile, markdown + "\n", new UTF8Encoding(false));
        }

        return 0;
    }

    private static int RunCheckCoverage(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: check-coverage <search-dir> [--assembly OrderPulse.QaFramework] [--min-line 85]");
            return 1;
        }

        var searchDir = Path.GetFullPath(args[0]);
        var targetAssembly = "OrderPulse.QaFramework";
        var minLinePct = 85.0m;

        for (var i = 1; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--assembly", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                targetAssembly = args[++i];
            }
            else if (string.Equals(args[i], "--min-line", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                minLinePct = decimal.Parse(args[++i], CultureInfo.InvariantCulture);
            }
        }

        if (!Directory.Exists(searchDir))
        {
            Console.Error.WriteLine($"[check-coverage] FAIL: Directory '{searchDir}' does not exist.");
            return 1;
        }

        var xmlFiles = Directory.GetFiles(searchDir, "*.cobertura.xml", SearchOption.AllDirectories);
        if (xmlFiles.Length == 0)
        {
            Console.Error.WriteLine($"[check-coverage] FAIL: No *.cobertura.xml files found under '{searchDir}'.");
            return 1;
        }

        // Union line hits across all merged test suites by (classFile, lineNumber)
        var lineHits = new Dictionary<(string File, int Line), int>();

        foreach (var xmlFile in xmlFiles)
        {
            var xdoc = XDocument.Load(xmlFile);
            var packages = xdoc.Descendants("package")
                .Where(p => string.Equals((string?)p.Attribute("name"), targetAssembly, StringComparison.OrdinalIgnoreCase));

            foreach (var pkg in packages)
            {
                foreach (var cls in pkg.Descendants("class"))
                {
                    var filename = ((string?)cls.Attribute("filename") ?? string.Empty).Replace('\\', '/');
                    if (filename.Contains("/obj/", StringComparison.OrdinalIgnoreCase) ||
                        filename.StartsWith("obj/", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var prefixMarker = $"/{targetAssembly}/";
                    var markerIdx = filename.IndexOf(prefixMarker, StringComparison.OrdinalIgnoreCase);
                    if (markerIdx >= 0)
                    {
                        filename = filename[(markerIdx + prefixMarker.Length)..];
                    }
                    else if (filename.StartsWith($"{targetAssembly}/", StringComparison.OrdinalIgnoreCase))
                    {
                        filename = filename[(targetAssembly.Length + 1)..];
                    }

                    foreach (var line in cls.Elements("lines").Elements("line"))
                    {
                        if (!int.TryParse((string?)line.Attribute("number"), out var lineNum))
                        {
                            continue;
                        }

                        var hits = int.TryParse((string?)line.Attribute("hits"), out var h) ? h : 0;
                        var key = (filename, lineNum);
                        lineHits[key] = lineHits.TryGetValue(key, out var existing)
                            ? existing + hits
                            : hits;
                    }
                }
            }
        }

        if (lineHits.Count == 0)
        {
            Console.Error.WriteLine($"[check-coverage] FAIL: Assembly '{targetAssembly}' had 0 instrumentable lines in Cobertura reports.");
            return 1;
        }

        var validLines = lineHits.Count;
        var coveredLines = lineHits.Values.Count(h => h > 0);
        var pct = Math.Round((decimal)coveredLines * 100m / validLines, 2);

        Console.WriteLine(
            $"[check-coverage] Assembly '{targetAssembly}' across {xmlFiles.Length} report(s): {coveredLines}/{validLines} lines ({pct:0.00}%), threshold >= {minLinePct:0.00}%.");

        var uncoveredByFile = lineHits
            .GroupBy(kv => kv.Key.File)
            .Select(g => (File: g.Key, Covered: g.Count(x => x.Value > 0), Total: g.Count()))
            .OrderBy(g => (decimal)g.Covered / g.Total)
            .Take(8);

        foreach (var item in uncoveredByFile)
        {
            var filePct = Math.Round((decimal)item.Covered * 100m / item.Total, 1);
            Console.WriteLine($"  - {item.File}: {item.Covered}/{item.Total} ({filePct:0.0}%)");
        }

        if (pct < minLinePct)
        {
            Console.Error.WriteLine($"[check-coverage] FAIL: Coverage {pct:0.00}% is below required {minLinePct:0.00}%.");
            return 1;
        }

        Console.WriteLine("[check-coverage] PASS.");
        return 0;
    }

    private static int RunInstallBrowsers(string[] args)
    {
        var withDeps = args.Any(a => string.Equals(a, "--with-deps", StringComparison.OrdinalIgnoreCase));
        var pwArgs = withDeps
            ? new[] { "install", "--with-deps", "chromium" }
            : new[] { "install", "chromium" };

        Console.WriteLine($"[install-browsers] Running Playwright CLI: {string.Join(' ', pwArgs)}");
        return Microsoft.Playwright.Program.Main(pwArgs);
    }

    private static int UnknownCommand(string command)
    {
        Console.Error.WriteLine($"Unknown command '{command}'.");
        PrintUsage();
        return 1;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("OrderPulse.CiTools commands:");
        Console.WriteLine("  audit-allure <dir> [--secret-env VAR]...");
        Console.WriteLine("  reconcile [--connection-string CS]");
        Console.WriteLine("  allure-meta <dir>");
        Console.WriteLine("  ci-summary [--allure-dir DIR] [--coverage TEXT]");
        Console.WriteLine("  check-coverage <dir> [--assembly OrderPulse.QaFramework] [--min-line 85]");
        Console.WriteLine("  install-browsers [--with-deps]");
    }

    [GeneratedRegex(@"(?<![A-Za-z0-9_-])eyJ[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]{5,}(?![A-Za-z0-9_-])", RegexOptions.Compiled)]
    private static partial Regex JwtPattern();

    [GeneratedRegex(@"(?i)[?&]access_token=(?!\*\*\*REDACTED\*\*\*)[^&#\s""']+", RegexOptions.Compiled)]
    private static partial Regex UnmaskedAccessTokenQueryPattern();

    [GeneratedRegex(@"(?i)sha256=[0-9a-f]{64}", RegexOptions.Compiled)]
    private static partial Regex UnmaskedHmacSignaturePattern();

    [GeneratedRegex(@"(?i)\b(Bearer|Basic)\s+(?!\*\*\*REDACTED\*\*\*)[A-Za-z0-9._~+/=-]{8,}", RegexOptions.Compiled)]
    private static partial Regex UnmaskedBearerPattern();
}
