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

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(pollInterval, TimeSpan.Zero);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var (matched, value) = await probe(token).WaitAsync(token);
                token.ThrowIfCancellationRequested();
                if (matched)
                {
                    return value!;
                }

                await Task.Delay(pollInterval, token);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException(timeoutMessageFactory());
        }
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
