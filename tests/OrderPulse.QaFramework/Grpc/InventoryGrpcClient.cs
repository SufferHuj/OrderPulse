using System.Globalization;
using Grpc.Core;
using Grpc.Net.Client;
using OrderPulse.Contracts.Inventory.V1;
using OrderPulse.QaFramework.Contracts;
using OrderPulse.QaFramework.Reporting;
using OrderPulse.QaFramework.Security;

namespace OrderPulse.QaFramework.Grpc;

public sealed class InventoryGrpcClient : IDisposable
{
    private readonly GrpcChannel _channel;
    private readonly InventoryService.InventoryServiceClient _client;
    private readonly SecretMasker _masker;
    private readonly string? _bearerToken;
    private readonly bool _ownsChannel;

    public InventoryGrpcClient(string grpcAddress, SecretMasker masker, string? bearerToken = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(grpcAddress);
        _masker = masker ?? throw new ArgumentNullException(nameof(masker));
        _bearerToken = bearerToken;
        if (!string.IsNullOrWhiteSpace(bearerToken))
        {
            _masker.RegisterSecret(bearerToken);
        }

        _channel = GrpcChannel.ForAddress(grpcAddress, new GrpcChannelOptions
        {
            HttpHandler = new SocketsHttpHandler
            {
                EnableMultipleHttp2Connections = true
            }
        });
        _client = new InventoryService.InventoryServiceClient(_channel);
        _ownsChannel = true;
    }

    private InventoryGrpcClient(GrpcChannel sharedChannel, SecretMasker masker, string? bearerToken)
    {
        _channel = sharedChannel;
        _client = new InventoryService.InventoryServiceClient(sharedChannel);
        _masker = masker;
        _bearerToken = bearerToken;
        _ownsChannel = false;
    }

    public InventoryGrpcClient WithToken(string accessToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        _masker.RegisterSecret(accessToken);
        return new InventoryGrpcClient(_channel, _masker, accessToken);
    }

    public Task<QaProduct> GetStockAsync(Guid productId, CancellationToken ct = default)
    {
        return AllureSafe.StepAsync($"gRPC InventoryService/GetStock ({productId:D})", async () =>
        {
            var reply = await _client.GetStockAsync(
                new GetStockRequest { ProductId = productId.ToString("D") },
                CreateHeaders(),
                cancellationToken: ct);
            return MapProduct(reply);
        });
    }

    public Task<IReadOnlyList<QaProduct>> ListLowStockAsync(int threshold, int limit = 50, CancellationToken ct = default)
    {
        return AllureSafe.StepAsync($"gRPC InventoryService/ListLowStock (threshold={threshold})", async () =>
        {
            var reply = await _client.ListLowStockAsync(
                new ListLowStockRequest { Threshold = threshold, Limit = limit },
                CreateHeaders(),
                cancellationToken: ct);
            return (IReadOnlyList<QaProduct>)reply.Items.Select(MapProduct).ToList();
        });
    }

    public Task<QaProduct> AdjustStockAsync(Guid productId, int delta, string reason = "QA gRPC adjustment", CancellationToken ct = default)
    {
        return AllureSafe.StepAsync($"gRPC InventoryService/AdjustStock ({productId:D}, delta={delta})", async () =>
        {
            var reply = await _client.AdjustStockAsync(
                new AdjustStockRequest
                {
                    ProductId = productId.ToString("D"),
                    Delta = delta,
                    Reason = reason
                },
                CreateHeaders(),
                cancellationToken: ct);
            return MapProduct(reply);
        });
    }

    public Task<IReadOnlyList<QaProduct>> BatchGetStockAsync(IEnumerable<Guid> productIds, CancellationToken ct = default)
    {
        return AllureSafe.StepAsync("gRPC InventoryService/BatchGetStock", async () =>
        {
            var req = new BatchGetStockRequest();
            req.ProductIds.AddRange(productIds.Select(id => id.ToString("D")));

            var reply = await _client.BatchGetStockAsync(req, CreateHeaders(), cancellationToken: ct);
            return (IReadOnlyList<QaProduct>)reply.Items.Select(MapProduct).ToList();
        });
    }

    private Metadata CreateHeaders()
    {
        var headers = new Metadata();
        if (!string.IsNullOrWhiteSpace(_bearerToken))
        {
            headers.Add("authorization", $"Bearer {_bearerToken}");
        }

        return headers;
    }

    private static QaProduct MapProduct(StockResponse r) =>
        new(
            Guid.Parse(r.ProductId),
            r.Sku,
            r.Name,
            decimal.Parse(r.Price, CultureInfo.InvariantCulture),
            r.Currency,
            r.StockTotal,
            r.StockAvailable,
            r.StockReserved,
            r.IsActive,
            DateTimeOffset.Parse(r.UpdatedAtUtc, CultureInfo.InvariantCulture));

    public void Dispose()
    {
        if (_ownsChannel)
        {
            _channel.Dispose();
        }
    }
}
