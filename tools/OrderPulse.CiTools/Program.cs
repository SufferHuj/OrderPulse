using OrderPulse.CiTools.Commands;

namespace OrderPulse.CiTools;

public static class Program
{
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
            "audit-allure" => AuditAllureCommand.Execute(rest),
            "reconcile" => await ReconcileCommand.ExecuteAsync(rest),
            "allure-meta" => AllureMetadataCommand.Execute(rest),
            "ci-summary" => CiSummaryCommand.Execute(rest),
            "check-coverage" => CheckCoverageCommand.Execute(rest),
            "install-browsers" => InstallBrowsersCommand.Execute(rest),
            _ => UnknownCommand(command)
        };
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
        Console.WriteLine("  ci-summary [--allure-dir DIR] [--coverage-status S] [--compose-smoke-status S] [--reconcile-status S] [--audit-status S]");
        Console.WriteLine("  check-coverage <dir> [--assembly OrderPulse.QaFramework] [--min-line 85]");
        Console.WriteLine("  install-browsers [--with-deps]");
    }
}
