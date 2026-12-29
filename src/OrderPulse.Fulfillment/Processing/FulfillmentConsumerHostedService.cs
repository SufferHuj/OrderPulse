using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderPulse.Fulfillment.Contracts;
using OrderPulse.Fulfillment.Messaging;
using OrderPulse.Fulfillment.Options;
using OrderPulse.Fulfillment.Realtime;
using OrderPulse.Fulfillment.Webhooks;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace OrderPulse.Fulfillment.Processing;

public sealed record FulfillmentDataSource(string ConnectionString);

public sealed class FulfillmentConsumerHostedService : BackgroundService
{
    private readonly FulfillmentTransactionProcessor _processor;
    private readonly IOptions<RabbitMqOptions> _rabbitOptions;
    private readonly IOptionsMonitor<FulfillmentOptions> _fulfillmentOptions;
    private readonly IOrderRealtimeNotifier _realtimeNotifier;
    private readonly IWebhookDispatcher _webhookDispatcher;
    private readonly IOutboxWakeupSignal _outboxSignal;
    private readonly ILogger<FulfillmentConsumerHostedService> _logger;

    public FulfillmentConsumerHostedService(
        FulfillmentTransactionProcessor processor,
        IOptions<RabbitMqOptions> rabbitOptions,
        IOptionsMonitor<FulfillmentOptions> fulfillmentOptions,
        IOrderRealtimeNotifier realtimeNotifier,
        IWebhookDispatcher webhookDispatcher,
        IOutboxWakeupSignal outboxSignal,
        ILogger<FulfillmentConsumerHostedService> logger)
    {
        _processor = processor;
        _rabbitOptions = rabbitOptions;
        _fulfillmentOptions = fulfillmentOptions;
        _realtimeNotifier = realtimeNotifier;
        _webhookDispatcher = webhookDispatcher;
        _outboxSignal = outboxSignal;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var factory = RabbitMqTopologyInitializer.CreateFactory(_rabbitOptions.Value);

        while (!stoppingToken.IsCancellationRequested)
        {
            IConnection? connection = null;
            IChannel? channel = null;
            try
            {
                connection = await factory.CreateConnectionAsync("orderpulse-fulfillment-consumer", stoppingToken);
                channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);
                await RabbitMqTopologyInitializer.EnsureTopologyAsync(channel, stoppingToken);
                await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: 10, global: false, cancellationToken: stoppingToken);

                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.ReceivedAsync += (_, ea) => HandleDeliveryAsync(channel, ea, stoppingToken);

                await channel.BasicConsumeAsync(
                    queue: MessagingTopology.FulfillmentQueue,
                    autoAck: false,
                    consumer: consumer,
                    cancellationToken: stoppingToken);

                _logger.LogInformation("Fulfillment consumer started on queue {Queue}.", MessagingTopology.FulfillmentQueue);
                await Task.Delay(Timeout.Infinite, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Fulfillment consumer disconnected; retrying in 1.5s.");
                await SafeDelayAsync(TimeSpan.FromMilliseconds(1500), stoppingToken);
            }
            finally
            {
                await RabbitMqTopologyInitializer.SafeDisposeAsync(channel, connection);
            }
        }
    }

    private async Task HandleDeliveryAsync(IChannel channel, BasicDeliverEventArgs ea, CancellationToken cancellationToken)
    {
        var rawBody = Encoding.UTF8.GetString(ea.Body.Span);
        var messageIdHeader = ea.BasicProperties.MessageId;
        var routingKey = ea.RoutingKey;

        if (!Guid.TryParse(messageIdHeader, out var messageId))
        {
            _logger.LogWarning("Rejecting message without valid UUID MessageId ({MessageId}) to DLQ.", messageIdHeader);
            await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: false, cancellationToken);
            return;
        }

        if (!TryDeserializeEvent(routingKey, rawBody, out var createdEvt, out var statusEvt, out var parseError))
        {
            _logger.LogWarning("Poison message {MessageId} on {RoutingKey} ({Error}); routing to DLQ.", messageId, routingKey, parseError);
            await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: false, cancellationToken);
            return;
        }

        var stepDelayMs = _fulfillmentOptions.CurrentValue.StepDelayMs;
        if (stepDelayMs > 0)
        {
            await Task.Delay(stepDelayMs, cancellationToken);
        }

        try
        {
            var outcome = await _processor.ProcessAsync(messageId, createdEvt, statusEvt, cancellationToken);
            if (!outcome.AlreadyProcessed)
            {
                await EmitPostCommitSideEffectsAsync(outcome, routingKey, messageId, rawBody, cancellationToken);
            }

            await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Host is stopping; let RabbitMQ redeliver the unacked message.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Transient error processing message {MessageId}; requeueing.", messageId);
            await SafeDelayAsync(TimeSpan.FromMilliseconds(200), cancellationToken);
            await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: true, cancellationToken);
        }
    }

    private async Task EmitPostCommitSideEffectsAsync(
        FulfillmentProcessOutcome outcome,
        string routingKey,
        Guid messageId,
        string rawBody,
        CancellationToken cancellationToken)
    {
        if (outcome.StatusChangedNotification is not null)
        {
            _outboxSignal.Signal();
            await _realtimeNotifier.NotifyOrderStatusChangedAsync(outcome.StatusChangedNotification, cancellationToken);
        }

        foreach (var stockNotification in outcome.StockNotifications)
        {
            await _realtimeNotifier.NotifyStockUpdatedAsync(stockNotification, cancellationToken);
        }

        await _webhookDispatcher.DispatchAsync(routingKey, messageId, rawBody, cancellationToken);
    }

    private static bool TryDeserializeEvent(
        string routingKey,
        string rawBody,
        out OrderCreatedIntegrationEvent? createdEvt,
        out OrderStatusChangedIntegrationEvent? statusEvt,
        out string? error)
    {
        createdEvt = null;
        statusEvt = null;
        error = null;

        try
        {
            if (string.Equals(routingKey, MessagingTopology.OrderCreatedRoutingKey, StringComparison.Ordinal))
            {
                createdEvt = JsonSerializer.Deserialize<OrderCreatedIntegrationEvent>(rawBody, OrderPulseJson.SerializerOptions);
                if (createdEvt is null || createdEvt.OrderId == Guid.Empty)
                {
                    error = "Invalid OrderCreated payload.";
                    return false;
                }

                return true;
            }

            if (string.Equals(routingKey, MessagingTopology.OrderStatusChangedRoutingKey, StringComparison.Ordinal))
            {
                statusEvt = JsonSerializer.Deserialize<OrderStatusChangedIntegrationEvent>(rawBody, OrderPulseJson.SerializerOptions);
                if (statusEvt is null || statusEvt.OrderId == Guid.Empty || string.IsNullOrWhiteSpace(statusEvt.NewStatus))
                {
                    error = "Invalid OrderStatusChanged payload.";
                    return false;
                }

                return true;
            }

            error = $"Unsupported routing key '{routingKey}'.";
            return false;
        }
        catch (JsonException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static async Task SafeDelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation during backoff.
        }
    }
}
