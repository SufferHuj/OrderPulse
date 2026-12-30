using Microsoft.AspNetCore.Mvc;
using OrderPulse.Api.Dtos;
using OrderPulse.Api.Services;

namespace OrderPulse.Api.Endpoints;

internal static class ProductEndpoints
{
    public static void MapProductEndpoints(this RouteGroupBuilder v1)
    {
        var products = v1.MapGroup("/products").WithTags("Products");

        products.MapGet("/", async (
                IProductService productService,
                [FromQuery] int? limit,
                [FromQuery] int? offset,
                CancellationToken ct) => Results.Ok(await productService.ListProductsAsync(limit ?? 50, offset ?? 0, ct)))
            .Produces<IReadOnlyList<ProductResponse>>(StatusCodes.Status200OK)
            .AllowAnonymous();

        products.MapGet("/{id:guid}", async (
                Guid id,
                IProductService productService,
                CancellationToken ct) => Results.Ok(await productService.GetProductAsync(id, ct)))
            .Produces<ProductResponse>(StatusCodes.Status200OK)
            .Produces<ProblemDetails>(StatusCodes.Status404NotFound)
            .AllowAnonymous();

        var admin = v1.MapGroup("/admin").WithTags("Admin");

        admin.MapPost("/products", async (
                [FromBody] CreateProductRequest request,
                IProductService productService,
                CancellationToken ct) =>
            {
                var created = await productService.CreateProductAsync(request, ct);
                return Results.Created($"/api/v1/products/{created.Id}", created);
            })
            .Produces<ProductResponse>(StatusCodes.Status201Created)
            .Produces<ProblemDetails>(StatusCodes.Status401Unauthorized)
            .Produces<ProblemDetails>(StatusCodes.Status403Forbidden)
            .Produces<ProblemDetails>(StatusCodes.Status409Conflict)
            .Produces<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)
            .RequireAuthorization(ApiEndpoints.AdminOnlyPolicy);

        admin.MapPatch("/products/{id:guid}/stock", async (
                Guid id,
                [FromBody] AdjustStockRestRequest request,
                IProductService productService,
                CancellationToken ct) => Results.Ok(await productService.AdjustStockAsync(id, request.Delta, ct)))
            .Produces<ProductResponse>(StatusCodes.Status200OK)
            .Produces<ProblemDetails>(StatusCodes.Status401Unauthorized)
            .Produces<ProblemDetails>(StatusCodes.Status403Forbidden)
            .Produces<ProblemDetails>(StatusCodes.Status404NotFound)
            .Produces<ProblemDetails>(StatusCodes.Status409Conflict)
            .RequireAuthorization(ApiEndpoints.OperatorOrAdminPolicy);
    }
}
