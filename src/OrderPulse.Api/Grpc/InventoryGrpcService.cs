using System.Globalization;
using System.Security.Claims;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using OrderPulse.Api.Dtos;
using OrderPulse.Api.Errors;
using OrderPulse.Api.Services;
using OrderPulse.Contracts.Inventory.V1;
using OrderPulse.Fulfillment.Contracts;

namespace OrderPulse.Api.Grpc;

[Authorize]
public sealed class InventoryGrpcService : InventoryService.InventoryServiceBase
{
    private readonly IProductService _productService;

    public InventoryGrpcService(IProductService productService)
    {
        _productService = productService;
    }

    public override async Task<StockResponse> GetStock(GetStockRequest request, ServerCallContext context)
    {
        if (!Guid.TryParse(request.ProductId, out var productId))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "product_id must be a valid UUID."));
        }

        try
        {
            var product = await _productService.GetProductAsync(productId, context.CancellationToken);
            return MapToGrpc(product);
        }
        catch (DomainException ex)
        {
            throw ToRpcException(ex);
        }
    }

    public override async Task<ListLowStockResponse> ListLowStock(ListLowStockRequest request, ServerCallContext context)
    {
        EnsureOperatorOrAdmin(context);

        var items = await _productService.ListLowStockAsync(request.Threshold, request.Limit, context.CancellationToken);
        var response = new ListLowStockResponse();
        response.Items.AddRange(items.Select(MapToGrpc));
        return response;
    }

    public override async Task<StockResponse> AdjustStock(AdjustStockRequest request, ServerCallContext context)
    {
        EnsureOperatorOrAdmin(context);

        if (!Guid.TryParse(request.ProductId, out var productId))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "product_id must be a valid UUID."));
        }

        try
        {
            var updated = await _productService.AdjustStockAsync(productId, request.Delta, context.CancellationToken);
            return MapToGrpc(updated);
        }
        catch (DomainException ex)
        {
            throw ToRpcException(ex);
        }
    }

    public override async Task<BatchGetStockResponse> BatchGetStock(BatchGetStockRequest request, ServerCallContext context)
    {
        var ids = new List<Guid>(request.ProductIds.Count);
        foreach (var rawId in request.ProductIds)
        {
            if (!Guid.TryParse(rawId, out var parsed))
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, $"Invalid product_id '{rawId}'."));
            }

            ids.Add(parsed);
        }

        var items = await _productService.BatchGetStockAsync(ids, context.CancellationToken);
        var response = new BatchGetStockResponse();
        response.Items.AddRange(items.Select(MapToGrpc));
        return response;
    }

    private static void EnsureOperatorOrAdmin(ServerCallContext context)
    {
        var user = context.GetHttpContext().User;
        var role = user.FindFirstValue(ClaimTypes.Role) ?? user.FindFirstValue("role");
        if (!string.Equals(role, UserRoles.Operator, StringComparison.Ordinal) &&
            !string.Equals(role, UserRoles.Admin, StringComparison.Ordinal))
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Operator or Admin role is required."));
        }
    }

    private static StockResponse MapToGrpc(ProductResponse p) =>
        new()
        {
            ProductId = p.Id.ToString("D"),
            Sku = p.Sku,
            Name = p.Name,
            Price = p.Price.ToString("0.00", CultureInfo.InvariantCulture),
            Currency = p.Currency,
            StockTotal = p.StockTotal,
            StockAvailable = p.StockAvailable,
            StockReserved = p.StockReserved,
            IsActive = p.IsActive,
            UpdatedAtUtc = p.UpdatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)
        };

    private static RpcException ToRpcException(DomainException ex)
    {
        var grpcCode = ex.StatusCode switch
        {
            StatusCodes.Status400BadRequest or StatusCodes.Status422UnprocessableEntity => StatusCode.InvalidArgument,
            StatusCodes.Status401Unauthorized => StatusCode.Unauthenticated,
            StatusCodes.Status403Forbidden => StatusCode.PermissionDenied,
            StatusCodes.Status404NotFound => StatusCode.NotFound,
            StatusCodes.Status409Conflict => StatusCode.FailedPrecondition,
            _ => StatusCode.Internal
        };

        return new RpcException(new Status(grpcCode, $"{ex.ErrorCode}: {ex.Message}"));
    }
}
