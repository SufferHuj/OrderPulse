using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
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
    private readonly Channel<QaRealtimeEnvelope> _channel = Channel.CreateUnbounded<QaRealtimeEnvelope>();
    private readonly ConcurrentQueue<QaRealtimeEnvelope> _history = new();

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

    public IReadOnlyCollection<QaRealtimeEnvelope> ReceivedHistory => _history.ToArray();

    public Task StartAsync(CancellationToken ct = default) => _connection.StartAsync(ct);

    public async Task<TEvent> WaitForEventAsync<TEvent>(
        Func<TEvent, bool> predicate,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(predicate);

        // First scan already-buffered history so events that arrived before WaitForEventAsync are never missed!
        foreach (var item in _history)
        {
            if (item.Payload is TEvent typedExisting && predicate(typedExisting))
            {
                return typedExisting;
            }
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        try
        {
            while (await _channel.Reader.WaitToReadAsync(cts.Token))
            {
                while (_channel.Reader.TryRead(out var envelope))
                {
                    if (envelope.Payload is TEvent typed && predicate(typed))
                    {
                        return typed;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Fall through to diagnostic timeout message.
        }

        var dump = string.Join(
            "; ",
            _history.Select(e => $"{e.EventName}:{_masker.MaskJsonOrText(JsonSerializer.Serialize(e.Payload))}"));

        throw new TimeoutException(
            $"Timed out after {timeout.TotalSeconds:0.##}s waiting for SignalR event '{typeof(TEvent).Name}'. Buffered events ({_history.Count}): [{dump}]");
    }

    private void Enqueue(string eventName, object payload)
    {
        var env = new QaRealtimeEnvelope(eventName, payload, DateTimeOffset.UtcNow);
        _history.Enqueue(env);
        _channel.Writer.TryWrite(env);
    }

    public async ValueTask DisposeAsync()
    {
        _channel.Writer.TryComplete();
        await _connection.DisposeAsync();
    }
}
