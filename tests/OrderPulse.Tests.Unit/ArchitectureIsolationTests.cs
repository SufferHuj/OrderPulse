using System.Xml.Linq;
using FluentAssertions;
using Xunit;

namespace OrderPulse.Tests.Unit;

public sealed class ArchitectureIsolationTests
{
    private static readonly string RepoRoot = LocateRepoRoot();

    [Theory]
    [InlineData("tests/OrderPulse.QaFramework/OrderPulse.QaFramework.csproj")]
    [InlineData("tests/OrderPulse.Tests.Unit/OrderPulse.Tests.Unit.csproj")]
    [InlineData("tests/OrderPulse.Tests.Api/OrderPulse.Tests.Api.csproj")]
    [InlineData("tests/OrderPulse.Tests.Database/OrderPulse.Tests.Database.csproj")]
    [InlineData("tests/OrderPulse.Tests.Concurrency/OrderPulse.Tests.Concurrency.csproj")]
    [InlineData("tests/OrderPulse.Tests.E2E/OrderPulse.Tests.E2E.csproj")]
    [InlineData("tests/OrderPulse.LoadTests/OrderPulse.LoadTests.csproj")]
    public void QaProjects_MustHaveZeroProjectReferencesToSrc(string relativeCsprojPath)
    {
        var fullPath = Path.Combine(RepoRoot, relativeCsprojPath.Replace('/', Path.DirectorySeparatorChar));
        File.Exists(fullPath).Should().BeTrue($"expected project file at {fullPath}");

        var doc = XDocument.Load(fullPath);
        var projectRefs = doc.Descendants("ProjectReference")
            .Select(e => ((string?)e.Attribute("Include") ?? string.Empty).Replace('\\', '/'))
            .Select(path => Path.GetFullPath(path, Path.GetDirectoryName(fullPath)!))
            .ToList();

        projectRefs.Should().NotContain(
            r => r.StartsWith(Path.Combine(RepoRoot, "src") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
            $"'{relativeCsprojPath}' must remain strictly isolated from SUT source assemblies");
    }

    [Fact]
    public void TestHarness_KeepsApplicationAssembliesOutOfTestCompilation()
    {
        var project = XDocument.Load(Path.Combine(RepoRoot, "tests", "OrderPulse.TestHarness", "OrderPulse.TestHarness.csproj"));
        var appReferences = project.Descendants("ProjectReference")
            .Where(r => ((string?)r.Attribute("Include"))?.Replace('\\', '/').Contains("/src/", StringComparison.OrdinalIgnoreCase) == true)
            .ToList();

        appReferences.Should().NotBeEmpty();
        foreach (var reference in appReferences)
        {
            ((string?)reference.Attribute("PrivateAssets") ?? string.Empty).Split(';').Should().Contain("compile");
        }
    }

    [Fact]
    public void MoneyFields_MustUseDecimalAndNeverFloatOrDouble()
    {
        var scanDirs = new[]
        {
            Path.Combine(RepoRoot, "src"),
            Path.Combine(RepoRoot, "tests", "OrderPulse.QaFramework", "Contracts")
        };

        var csFiles = scanDirs
            .SelectMany(d => Directory.GetFiles(d, "*.cs", SearchOption.AllDirectories))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                        !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase));

        foreach (var file in csFiles)
        {
            var text = File.ReadAllText(file);
            text.Should().NotMatchRegex(@"\b(float|double)\s+(Price|UnitPrice|TotalAmount|LineTotal)\b",
                $"monetary property in {Path.GetFileName(file)} must strictly use decimal");
        }
    }

    private static string LocateRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "OrderPulse.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Could not locate OrderPulse.sln root.");
    }
}
