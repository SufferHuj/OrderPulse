using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using OrderPulse.Api.Data.Entities;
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
        var userIdClaim = Context.User?.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? Context.User?.FindFirstValue("sub");

        if (Guid.TryParse(userIdClaim, out var userId))
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, UserGroup(userId));
        }

        var role = Context.User?.FindFirstValue(ClaimTypes.Role)
            ?? Context.User?.FindFirstValue("role");

        if (string.Equals(role, UserRoles.Operator, StringComparison.Ordinal) ||
            string.Equals(role, UserRoles.Admin, StringComparison.Ordinal))
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, OperatorsGroup);
        }

        await base.OnConnectedAsync();
    }
}

public sealed class InProcessOrderRealtimeNotifier : IOrderRealtimeNotifier
{
    private readonly IHubContext<OrdersHub> _hubContext;

    public InProcessOrderRealtimeNotifier(IHubContext<OrdersHub> hubContext)
    {
        _hubContext = hubContext;
    }

    public Task NotifyOrderCreatedAsync(OrderEventDto payload, CancellationToken cancellationToken = default)
    {
        var groups = new[] { OrdersHub.UserGroup(payload.UserId), OrdersHub.OperatorsGroup };
        return _hubContext.Clients.Groups(groups).SendAsync("OrderCreated", payload, cancellationToken);
    }

    public Task NotifyOrderStatusChangedAsync(OrderStatusChangedEventDto payload, CancellationToken cancellationToken = default)
    {
        var groups = new[] { OrdersHub.UserGroup(payload.UserId), OrdersHub.OperatorsGroup };
        return _hubContext.Clients.Groups(groups).SendAsync("OrderStatusChanged", payload, cancellationToken);
    }

    public Task NotifyStockUpdatedAsync(StockUpdatedEventDto payload, CancellationToken cancellationToken = default)
    {
        return _hubContext.Clients.All.SendAsync("StockUpdated", payload, cancellationToken);
    }
}
