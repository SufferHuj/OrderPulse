using System.Security.Cryptography;
using System.Text;
using OrderPulse.Api.Dtos;
using OrderPulse.Api.Errors;

namespace OrderPulse.Api.Services;

public static class OrderRequestHasher
{
    public const int MaxDistinctItemsPerOrder = 50;
    public const int MaxIdempotencyKeyLength = 128;

    public static (IReadOnlyList<CreateOrderItemRequest> SortedItems, string? NormalizedIdempotencyKey, string CanonicalHash)
        ValidateAndNormalize(CreateOrderRequest request, string? rawIdempotencyKey)
    {
        if (request.Items is null || request.Items.Count == 0)
        {
            throw DomainException.Unprocessable("VALIDATION_ERROR", "Order must contain at least one item.");
        }

        if (request.Items.Count > MaxDistinctItemsPerOrder)
        {
            throw DomainException.Unprocessable(
                "VALIDATION_ERROR",
                $"Order cannot contain more than {MaxDistinctItemsPerOrder} distinct items.");
        }

        var seenProducts = new HashSet<Guid>();
        foreach (var item in request.Items)
        {
            if (item.ProductId == Guid.Empty)
            {
                throw DomainException.Unprocessable("VALIDATION_ERROR", "Item product_id must be a valid non-empty UUID.");
            }

            if (item.Quantity <= 0)
            {
                throw DomainException.Unprocessable("VALIDATION_ERROR", "Item quantity must be strictly positive.");
            }

            if (!seenProducts.Add(item.ProductId))
            {
                throw DomainException.Unprocessable(
                    "DUPLICATE_ORDER_ITEMS",
                    $"Duplicate product_id '{item.ProductId}' in order items.");
            }
        }

        var idempotencyKey = string.IsNullOrWhiteSpace(rawIdempotencyKey) ? null : rawIdempotencyKey.Trim();
        if (idempotencyKey is not null && idempotencyKey.Length > MaxIdempotencyKeyLength)
        {
            throw DomainException.Unprocessable(
                "VALIDATION_ERROR",
                $"Idempotency-Key must not exceed {MaxIdempotencyKeyLength} characters.");
        }

        var sortedItems = request.Items
            .OrderBy(i => i.ProductId.ToString("D"), StringComparer.OrdinalIgnoreCase)
            .ToList();

        var canonicalHash = ComputeHash(sortedItems, request.AutoFulfill);
        return (sortedItems, idempotencyKey, canonicalHash);
    }

    public static string ComputeHash(IReadOnlyList<CreateOrderItemRequest> sortedItems, bool autoFulfill)
    {
        var sb = new StringBuilder();
        sb.Append("auto_fulfill=").Append(autoFulfill ? '1' : '0');
        foreach (var item in sortedItems)
        {
            sb.Append('|').Append(item.ProductId.ToString("D")).Append(':').Append(item.Quantity);
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
