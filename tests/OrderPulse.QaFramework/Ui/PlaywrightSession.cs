using System.Collections.Concurrent;
using Microsoft.Playwright;
using OrderPulse.QaFramework.Config;
using OrderPulse.QaFramework.Reporting;
using OrderPulse.QaFramework.Security;

namespace OrderPulse.QaFramework.Ui;

public sealed class PlaywrightSession : IAsyncDisposable
{
    private readonly TestSettings _settings;
    private readonly SecretMasker _masker;
    private readonly string _testName;
    private readonly ConcurrentQueue<string> _maskedConsoleLines = new();

    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private IBrowserContext? _context;
    private bool _failed;

    private PlaywrightSession(TestSettings settings, SecretMasker masker, string testName)
    {
        _settings = settings;
        _masker = masker;
        _testName = SanitizeFileName(testName);
    }

    public IPage Page { get; private set; } = null!;

    public IReadOnlyCollection<string> MaskedConsoleMessages => _maskedConsoleLines.ToArray();

    public static async Task<PlaywrightSession> CreateAsync(
        string baseUrl,
        TestSettings settings,
        SecretMasker masker,
        string testName)
    {
        var session = new PlaywrightSession(settings, masker, testName);
        try
        {
            await session.InitializeAsync(baseUrl);
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    public static async Task RunAsync(
        string baseUrl,
        TestSettings settings,
        SecretMasker masker,
        string testName,
        Func<PlaywrightSession, Task> testBody)
    {
        await using var session = await CreateAsync(baseUrl, settings, masker, testName);
        try
        {
            await testBody(session);
        }
        catch
        {
            session.MarkFailed();
            throw;
        }
    }

    public void MarkFailed() => _failed = true;

    private async Task InitializeAsync(string baseUrl)
    {
        _playwright = await Playwright.CreateAsync();
        _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            Headless = !_settings.PlaywrightHeaded
        });

        _context = await _browser.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = baseUrl.TrimEnd('/'),
            ViewportSize = new ViewportSize { Width = 1366, Height = 900 }
        });

        await _context.Tracing.StartAsync(new TracingStartOptions
        {
            Screenshots = true,
            Snapshots = true,
            Sources = false
        });

        Page = await _context.NewPageAsync();
        Page.Console += (_, msg) =>
        {
            _maskedConsoleLines.Enqueue($"[{msg.Type}] {_masker.MaskJsonOrText(msg.Text)}");
        };
        Page.PageError += (_, err) =>
        {
            _maskedConsoleLines.Enqueue($"[pageerror] {_masker.MaskJsonOrText(err)}");
        };
    }

    public async ValueTask DisposeAsync()
    {
        // Dispose in reverse order even if closing a context or browser fails.
        using var playwright = _playwright;
        await using var browser = _browser;
        await using var context = _context;
        if (_context is not null)
        {
            if (_failed)
            {
                try
                {
                    if (Page is not null)
                    {
                        var screenshot = await Page.ScreenshotAsync(new PageScreenshotOptions
                        {
                            FullPage = true,
                            Mask = [Page.Locator("input[type=password], input[autocomplete=current-password], input[autocomplete=new-password]")]
                        });
                        AllureSafe.AddBinaryAttachment("failure-screenshot", "image/png", screenshot, ".png");
                    }
                }
                catch
                {
                    // Ignore screenshot failure if page crashed.
                }

                try
                {
                    var consoleDump = string.Join("\n", _maskedConsoleLines);
                    AllureSafe.AddTextAttachment("browser-console", "text/plain", consoleDump, ".log");
                }
                catch
                {
                    // Ignore console attachment failure.
                }

                try
                {
                    // Save raw Playwright trace outside public allure-results to prevent secret leakage.
                    Directory.CreateDirectory(_settings.PlaywrightTracesDirectory);
                    var tracePath = Path.Combine(
                        _settings.PlaywrightTracesDirectory,
                        $"{_testName}-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}.zip");
                    await _context.Tracing.StopAsync(new TracingStopOptions { Path = tracePath });
                }
                catch
                {
                    // Ignore trace stop failure.
                }
            }
            else
            {
                try
                {
                    await _context.Tracing.StopAsync();
                }
                catch
                {
                    // Ignore trace stop failure.
                }
            }
        }
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        return new string(chars);
    }
}
