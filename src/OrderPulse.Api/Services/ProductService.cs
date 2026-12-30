using Microsoft.EntityFrameworkCore;
using Npgsql;
using OrderPulse.Api.Data;
using OrderPulse.Api.Data.Entities;
using OrderPulse.Api.Dtos;
using OrderPulse.Api.Errors;
using OrderPulse.Fulfillment.Contracts;
using OrderPulse.Fulfillment.Realtime;

namespace OrderPulse.Api.Services;

public sealed class ProductService : IProductService
{
    private readonly OrderPulseDbContext _db;
    private readonly IOrderRealtimeNotifier _realtimeNotifier;
    private readonly TimeProvider _timeProvider;

    public ProductService(
        OrderPulseDbContext db,
        IOrderRealtimeNotifier realtimeNotifier,
        TimeProvider? timeProvider = null)
    {
        _db = db;
        _realtimeNotifier = realtimeNotifier;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<IReadOnlyList<ProductResponse>> ListProductsAsync(
        int limit = 50,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var clampedLimit = Math.Clamp(limit, 1, 200);
        var clampedOffset = Math.Max(0, offset);

        var products = await _db.Products
            .AsNoTracking()
            .Where(p => p.IsActive)
            .OrderBy(p => p.Sku)
            .Skip(clampedOffset)
            .Take(clampedLimit)
            .ToListAsync(cancellationToken);

        return products.Select(MapProduct).ToList();
    }

    public async Task<ProductResponse> GetProductAsync(Guid productId, CancellationToken cancellationToken = default)
    {
        var product = await _db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == productId, cancellationToken)
            ?? throw DomainException.NotFound("PRODUCT_NOT_FOUND", $"Product '{productId}' was not found.");

        return MapProduct(product);
    }

    public async Task<ProductResponse> CreateProductAsync(CreateProductRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Sku) || request.Sku.Trim().Length > 64)
        {
            throw DomainException.Unprocessable("VALIDATION_ERROR", "SKU is required and must be at most 64 characters.");
        }

        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Trim().Length > 200)
        {
            throw DomainException.Unprocessable("VALIDATION_ERROR", "Product name is required and must be at most 200 characters.");
        }

        if (request.Price <= 0m || decimal.Round(request.Price, 2) != request.Price)
        {
            throw DomainException.Unprocessable("VALIDATION_ERROR", "Price must be > 0 with at most 2 decimal places.");
        }

        var currency = request.Currency?.Trim().ToUpperInvariant() ?? string.Empty;
        if (!SupportedCurrencies.All.Contains(currency))
        {
            throw DomainException.Unprocessable("VALIDATION_ERROR", "Currency must be one of: RUB, USD, EUR.");
        }

        if (request.InitialStock < 0)
        {
            throw DomainException.Unprocessable("VALIDATION_ERROR", "Initial stock cannot be negative.");
        }

        var sku = request.Sku.Trim().ToUpperInvariant();
        var now = _timeProvider.GetUtcNow();

        var product = new Product
        {
            Id = Guid.NewGuid(),
            Sku = sku,
            Name = request.Name.Trim(),
            Price = request.Price,
            Currency = currency,
            StockTotal = request.InitialStock,
            StockAvailable = request.InitialStock,
            StockReserved = 0,
            IsActive = true,
            UpdatedAt = now
        };

        _db.Products.Add(product);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg && pg.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw DomainException.Conflict("DUPLICATE_SKU", $"Product with SKU '{sku}' already exists.");
        }

        await _realtimeNotifier.NotifyStockUpdatedAsync(
            new StockUpdatedEventDto(product.Id, product.Sku, product.StockTotal, product.StockAvailable, product.StockReserved, product.UpdatedAt),
            cancellationToken);

        return MapProduct(product);
    }

    public async Task<ProductResponse> AdjustStockAsync(Guid productId, int delta, CancellationToken cancellationToken = default)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(cancellationToken);

        var product = await _db.Products
            .FromSqlInterpolated($"SELECT * FROM products WHERE id = {productId} FOR UPDATE")
            .FirstOrDefaultAsync(cancellationToken);

        if (product is null)
        {
            await tx.RollbackAsync(cancellationToken);
            throw DomainException.NotFound("PRODUCT_NOT_FOUND", $"Product '{productId}' was not found.");
        }

        var newAvailable = product.StockAvailable + delta;
        var newTotal = product.StockTotal + delta;

        if (newAvailable < 0 || newTotal < 0)
        {
            await tx.RollbackAsync(cancellationToken);
            throw DomainException.Conflict(
                "INSUFFICIENT_AVAILABLE_STOCK",
                $"Cannot apply stock delta {delta}: available stock is {product.StockAvailable}.");
        }

        product.StockAvailable = newAvailable;
        product.StockTotal = newTotal;
        product.UpdatedAt = _timeProvider.GetUtcNow();

        await _db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        await _realtimeNotifier.NotifyStockUpdatedAsync(
            new StockUpdatedEventDto(product.Id, product.Sku, product.StockTotal, product.StockAvailable, product.StockReserved, product.UpdatedAt),
            cancellationToken);

        return MapProduct(product);
    }

    public async Task<IReadOnlyList<ProductResponse>> ListLowStockAsync(
        int threshold,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var effectiveThreshold = Math.Max(0, threshold);
        var effectiveLimit = limit <= 0 ? 50 : Math.Clamp(limit, 1, 200);

        var items = await _db.Products
            .AsNoTracking()
            .Where(p => p.IsActive && p.StockAvailable <= effectiveThreshold)
            .OrderBy(p => p.StockAvailable)
            .ThenBy(p => p.Sku)
            .Take(effectiveLimit)
            .ToListAsync(cancellationToken);

        return items.Select(MapProduct).ToList();
    }

    public async Task<IReadOnlyList<ProductResponse>> BatchGetStockAsync(
        IReadOnlyCollection<Guid> productIds,
        CancellationToken cancellationToken = default)
    {
        if (productIds.Count == 0)
        {
            return Array.Empty<ProductResponse>();
        }

        var items = await _db.Products
            .AsNoTracking()
            .Where(p => productIds.Contains(p.Id))
            .OrderBy(p => p.Sku)
            .ToListAsync(cancellationToken);

        return items.Select(MapProduct).ToList();
    }

    public static ProductResponse MapProduct(Product p) =>
        new(p.Id, p.Sku, p.Name, p.Price, p.Currency, p.StockTotal, p.StockAvailable, p.StockReserved, p.IsActive, p.UpdatedAt);
}
