using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using OrderPulse.Fulfillment.Contracts;
using OrderPulse.Fulfillment.Realtime;

namespace OrderPulse.Api.Hubs;

[Authorize]
public sealed class OrdersHub : Hub
{
    public const string OperatorsGroup = "role:operators";
    public static string UserGroup(Guid userId) => $"user:{userId:D}";

    public override async Task OnConnectedAsync()
    {
        var role = Context.User?.FindFirstValue(ClaimTypes.Role)
            ?? Context.User?.FindFirstValue("role");

        if (string.Equals(role, UserRoles.Operator, StringComparison.Ordinal) ||
            string.Equals(role, UserRoles.Admin, StringComparison.Ordinal))
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, OperatorsGroup);
        }
        else
        {
            var userIdClaim = Context.User?.FindFirstValue(ClaimTypes.NameIdentifier)
                ?? Context.User?.FindFirstValue("sub");

            if (Guid.TryParse(userIdClaim, out var userId))
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, UserGroup(userId));
            }
        }

        await base.OnConnectedAsync();
    }
}

public sealed class InProcessOrderRealtimeNotifier : IOrderRealtimeNotifier
{
    private readonly IHubContext<OrdersHub> _hubContext;
    private readonly ILogger<InProcessOrderRealtimeNotifier> _logger;

    public InProcessOrderRealtimeNotifier(
        IHubContext<OrdersHub> hubContext,
        ILogger<InProcessOrderRealtimeNotifier> logger)
    {
        _hubContext = hubContext;
        _logger = logger;
    }

    public Task NotifyOrderCreatedAsync(OrderEventDto payload, CancellationToken cancellationToken = default)
    {
        var groups = new[] { OrdersHub.UserGroup(payload.UserId), OrdersHub.OperatorsGroup };
        return SafeSendAsync(
            "OrderCreated",
            () => _hubContext.Clients.Groups(groups).SendAsync("OrderCreated", payload, CancellationToken.None));
    }

    public Task NotifyOrderStatusChangedAsync(OrderStatusChangedEventDto payload, CancellationToken cancellationToken = default)
    {
        var groups = new[] { OrdersHub.UserGroup(payload.UserId), OrdersHub.OperatorsGroup };
        return SafeSendAsync(
            "OrderStatusChanged",
            () => _hubContext.Clients.Groups(groups).SendAsync("OrderStatusChanged", payload, CancellationToken.None));
    }

    public Task NotifyStockUpdatedAsync(StockUpdatedEventDto payload, CancellationToken cancellationToken = default)
    {
        return SafeSendAsync(
            "StockUpdated",
            () => _hubContext.Clients.All.SendAsync("StockUpdated", payload, CancellationToken.None));
    }

    private async Task SafeSendAsync(string eventName, Func<Task> sendAction)
    {
        try
        {
            await sendAction();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Best-effort SignalR broadcast '{EventName}' failed after commit.", eventName);
        }
    }
}
