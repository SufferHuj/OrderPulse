using System.Text;
using System.Text.Json;

namespace OrderPulse.CiTools.Commands;

public static class AllureMetadataCommand
{
    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };

    public static int Execute(string[] args)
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

        var utf8NoBom = new UTF8Encoding(false);
        File.WriteAllText(Path.Combine(dir, "environment.properties"), envProps, utf8NoBom);

        var executor = new
        {
            name = "GitHub Actions",
            type = "github",
            buildOrder = long.TryParse(Environment.GetEnvironmentVariable("GITHUB_RUN_NUMBER"), out var n) ? n : 1L,
            buildName = $"CI Run #{Environment.GetEnvironmentVariable("GITHUB_RUN_NUMBER") ?? "local"} (seed={seed})",
            buildUrl = runId == "local" ? string.Empty : $"{serverUrl}/{repo}/actions/runs/{runId}",
            reportName = "OrderPulse Multi-Layer QA Report"
        };

        File.WriteAllText(Path.Combine(dir, "executor.json"), JsonSerializer.Serialize(executor, IndentedJsonOptions), utf8NoBom);

        var categories = new object[]
        {
            new { name = "Contract & Schema Violations", matchedStatuses = new[] { "failed" }, messageRegex = ".*ContractValidationException.*" },
            new { name = "Unexpected HTTP / gRPC Status", matchedStatuses = new[] { "failed" }, messageRegex = ".*(UnexpectedStatusException|RpcException).*" },
            new { name = "Async Event / UI Timeouts", matchedStatuses = new[] { "failed", "broken" }, messageRegex = ".*TimeoutException.*" },
            new { name = "Inventory / Domain Invariant Failures", matchedStatuses = new[] { "failed" }, messageRegex = ".*(stock_available|total_amount|reservation).*" }
        };

        File.WriteAllText(Path.Combine(dir, "categories.json"), JsonSerializer.Serialize(categories, IndentedJsonOptions), utf8NoBom);

        Console.WriteLine($"[allure-meta] Generated environment.properties, executor.json, categories.json in '{dir}'.");
        return 0;
    }
}

public static class CiSummaryCommand
{
    public static int Execute(string[] args)
    {
        var allureDir = "allure-results";
        var coverageStatus = "n/a";
        var composeSmokeStatus = "n/a";
        var reconcileStatus = "n/a";
        var auditStatus = "n/a";

        for (var i = 0; i < args.Length; i++)
        {
            if (i + 1 >= args.Length)
            {
                break;
            }

            if (string.Equals(args[i], "--allure-dir", StringComparison.OrdinalIgnoreCase))
            {
                allureDir = args[++i];
            }
            else if (string.Equals(args[i], "--coverage-status", StringComparison.OrdinalIgnoreCase))
            {
                coverageStatus = args[++i];
            }
            else if (string.Equals(args[i], "--compose-smoke-status", StringComparison.OrdinalIgnoreCase))
            {
                composeSmokeStatus = args[++i];
            }
            else if (string.Equals(args[i], "--reconcile-status", StringComparison.OrdinalIgnoreCase))
            {
                reconcileStatus = args[++i];
            }
            else if (string.Equals(args[i], "--audit-status", StringComparison.OrdinalIgnoreCase))
            {
                auditStatus = args[++i];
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
        sb.AppendLine("| Gate / Metric | Status |");
        sb.AppendLine("| :--- | :--- |");
        sb.AppendLine($"| **TEST_SEED** | `{seed}` |");
        sb.AppendLine($"| **Allure Integration Results** | `{passed + failed + broken + skipped}` total (Passed: `{passed}`, Failed: `{failed}`, Broken: `{broken}`, Skipped: `{skipped}`) |");
        sb.AppendLine($"| **QaFramework Coverage (>= 85%)** | `{coverageStatus}` |");
        sb.AppendLine($"| **Cross-Process Compose E2E Smoke** | `{composeSmokeStatus}` |");
        sb.AppendLine($"| **NBomber SLA & DB Reconcile** | `{reconcileStatus}` |");
        sb.AppendLine($"| **Allure Secret Audit** | `{auditStatus}` |");

        var markdown = sb.ToString();
        Console.WriteLine(markdown);

        var summaryFile = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
        if (!string.IsNullOrWhiteSpace(summaryFile))
        {
            File.AppendAllText(summaryFile, markdown + "\n", new UTF8Encoding(false));
        }

        return 0;
    }
}

public static class InstallBrowsersCommand
{
    public static int Execute(string[] args)
    {
        var withDeps = args.Any(a => string.Equals(a, "--with-deps", StringComparison.OrdinalIgnoreCase));
        var pwArgs = withDeps
            ? new[] { "install", "--with-deps", "chromium" }
            : new[] { "install", "chromium" };

        Console.WriteLine($"[install-browsers] Running Playwright CLI: {string.Join(' ', pwArgs)}");
        return Microsoft.Playwright.Program.Main(pwArgs);
    }
}
