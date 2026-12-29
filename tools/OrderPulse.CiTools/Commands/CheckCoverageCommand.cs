using System.Globalization;
using System.Xml.Linq;

namespace OrderPulse.CiTools.Commands;

public static class CheckCoverageCommand
{
    public static int Execute(string[] args)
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
                    var filename = NormalizeSourceFile((string?)cls.Attribute("filename"), targetAssembly);
                    if (filename is null)
                    {
                        continue;
                    }

                    foreach (var line in cls.Elements("lines").Elements("line"))
                    {
                        if (!int.TryParse((string?)line.Attribute("number"), out var lineNum))
                        {
                            continue;
                        }

                        var hits = int.TryParse((string?)line.Attribute("hits"), out var h) ? h : 0;
                        var key = (filename, lineNum);
                        lineHits[key] = lineHits.TryGetValue(key, out var existing) ? existing + hits : hits;
                    }
                }
            }
        }

        if (lineHits.Count == 0)
        {
            Console.Error.WriteLine($"[check-coverage] FAIL: Assembly '{targetAssembly}' had 0 instrumentable lines.");
            return 1;
        }

        var validLines = lineHits.Count;
        var coveredLines = lineHits.Values.Count(h => h > 0);
        var pct = Math.Round((decimal)coveredLines * 100m / validLines, 2);

        Console.WriteLine(
            $"[check-coverage] Assembly '{targetAssembly}' across {xmlFiles.Length} report(s): {coveredLines}/{validLines} lines ({pct:0.00}%), threshold >= {minLinePct:0.00}%.");

        var lowestFiles = lineHits
            .GroupBy(kv => kv.Key.File)
            .Select(g => (File: g.Key, Covered: g.Count(x => x.Value > 0), Total: g.Count()))
            .OrderBy(g => (decimal)g.Covered / g.Total)
            .Take(8);

        foreach (var item in lowestFiles)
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

    private static string? NormalizeSourceFile(string? rawFilename, string targetAssembly)
    {
        var filename = (rawFilename ?? string.Empty).Replace('\\', '/');
        if (filename.Contains("/obj/", StringComparison.OrdinalIgnoreCase) ||
            filename.StartsWith("obj/", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var prefixMarker = $"/{targetAssembly}/";
        var markerIdx = filename.IndexOf(prefixMarker, StringComparison.OrdinalIgnoreCase);
        if (markerIdx >= 0)
        {
            return filename[(markerIdx + prefixMarker.Length)..];
        }

        if (filename.StartsWith($"{targetAssembly}/", StringComparison.OrdinalIgnoreCase))
        {
            return filename[(targetAssembly.Length + 1)..];
        }

        return filename;
    }
}
