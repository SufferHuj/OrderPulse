using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using OrderPulse.QaFramework.Contracts;
using OrderPulse.QaFramework.Security;

namespace OrderPulse.QaFramework.Realtime;

public sealed record QaRealtimeEnvelope(
    string EventName,
    object Payload,
    DateTimeOffset ReceivedAtUtc);

public sealed class OrderSignalRClient : IAsyncDisposable
{
    private readonly HubConnection _connection;
    private readonly SecretMasker _masker;
    private readonly object _sync = new();
    private readonly List<QaRealtimeEnvelope> _history = new();
    private TaskCompletionSource<bool> _arrivalSignal = CreateSignal();
    private bool _disposed;

    public OrderSignalRClient(string baseUrl, string accessToken, SecretMasker masker)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        _masker = masker ?? throw new ArgumentNullException(nameof(masker));
        _masker.RegisterSecret(accessToken);

        var hubUrl = $"{baseUrl.TrimEnd('/')}/hubs/orders";

        _connection = new HubConnectionBuilder()
            .WithUrl(hubUrl, opts =>
            {
                opts.AccessTokenProvider = () => Task.FromResult<string?>(accessToken);
            })
            .AddJsonProtocol(opts =>
            {
                opts.PayloadSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
                opts.PayloadSerializerOptions.PropertyNameCaseInsensitive = true;
            })
            .WithAutomaticReconnect()
            .Build();

        _connection.On<QaOrderCreatedEvent>("OrderCreated", evt => Enqueue("OrderCreated", evt));
        _connection.On<QaOrderStatusChangedEvent>("OrderStatusChanged", evt => Enqueue("OrderStatusChanged", evt));
        _connection.On<QaStockUpdatedEvent>("StockUpdated", evt => Enqueue("StockUpdated", evt));
    }

    public IReadOnlyCollection<QaRealtimeEnvelope> ReceivedHistory
    {
        get
        {
            lock (_sync)
            {
                return _history.ToArray();
            }
        }
    }

    public Task StartAsync(CancellationToken ct = default) => _connection.StartAsync(ct);

    public async Task<TEvent> WaitForEventAsync<TEvent>(
        Func<TEvent, bool> predicate,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(predicate);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        var cursor = 0;

        try
        {
            while (true)
            {
                Task<bool> nextSignal;
                lock (_sync)
                {
                    while (cursor < _history.Count)
                    {
                        var item = _history[cursor++];
                        if (item.Payload is TEvent typed && predicate(typed))
                        {
                            return typed;
                        }
                    }

                    if (_disposed)
                    {
                        break;
                    }

                    nextSignal = _arrivalSignal.Task;
                }

                await nextSignal.WaitAsync(cts.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Fall through to diagnostic timeout message.
        }

        var snapshot = ReceivedHistory;
        var dump = string.Join(
            "; ",
            snapshot.Select(e => $"{e.EventName}:{_masker.MaskJsonOrText(JsonSerializer.Serialize(e.Payload))}"));

        throw new TimeoutException(
            $"Timed out after {timeout.TotalSeconds:0.##}s waiting for SignalR event '{typeof(TEvent).Name}'. Buffered events ({snapshot.Count}): [{dump}]");
    }

    private void Enqueue(string eventName, object payload)
    {
        TaskCompletionSource<bool> toRelease;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _history.Add(new QaRealtimeEnvelope(eventName, payload, DateTimeOffset.UtcNow));
            toRelease = _arrivalSignal;
            _arrivalSignal = CreateSignal();
        }

        toRelease.TrySetResult(true);
    }

    private static TaskCompletionSource<bool> CreateSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async ValueTask DisposeAsync()
    {
        TaskCompletionSource<bool> toRelease;
        lock (_sync)
        {
            _disposed = true;
            toRelease = _arrivalSignal;
        }

        toRelease.TrySetResult(false);
        await _connection.DisposeAsync();
    }
}
