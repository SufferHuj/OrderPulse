using System.Diagnostics;

namespace OrderPulse.QaFramework.Polling;

public static class BoundedPoller
{
    public static async Task<T> WaitForAsync<T>(
        Func<CancellationToken, Task<(bool Matched, T? Value)>> probe,
        TimeSpan timeout,
        TimeSpan pollInterval,
        Func<string> timeoutMessageFactory,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(timeoutMessageFactory);

        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            var (matched, value) = await probe(ct);
            if (matched)
            {
                return value!;
            }

            await Task.Delay(pollInterval, ct);
        }

        throw new TimeoutException(timeoutMessageFactory());
    }

    public static async Task WaitUntilAsync(
        Func<CancellationToken, Task<bool>> probe,
        TimeSpan timeout,
        TimeSpan pollInterval,
        Func<string> timeoutMessageFactory,
        CancellationToken ct = default)
    {
        await WaitForAsync(
            async token => (await probe(token), true),
            timeout,
            pollInterval,
            timeoutMessageFactory,
            ct);
    }
}
