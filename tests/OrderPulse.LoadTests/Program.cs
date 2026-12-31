using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Grpc.Core;
using Grpc.Net.Client;
using NBomber.CSharp;
using OrderPulse.Contracts.Inventory.V1;
using OrderPulse.QaFramework.Api;
using OrderPulse.QaFramework.Config;
using OrderPulse.QaFramework.Contracts;
using OrderPulse.QaFramework.Http;
using OrderPulse.QaFramework.Security;

namespace OrderPulse.LoadTests;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var settings = TestSettings.FromEnvironment(key => key switch
        {
            "TEST_BASE_URL" => GetArg(args, "--base-url") ?? Environment.GetEnvironmentVariable(key),
            "TEST_GRPC_URL" => GetArg(args, "--grpc-url") ?? Environment.GetEnvironmentVariable(key),
            _ => Environment.GetEnvironmentVariable(key)
        });
        var baseUrl = settings.ExternalBaseUrl ?? "http://127.0.0.1:5000";
        var grpcUrl = settings.ExternalGrpcUrl ?? "http://127.0.0.1:5001";
        var durationSec = int.TryParse(GetArg(args, "--duration"), out var d) ? Math.Clamp(d, 5, 300) : 15;

        Console.WriteLine($"[OrderPulse.LoadTests] BaseUrl={baseUrl} | GrpcUrl={grpcUrl} | Duration={durationSec}s");

        var masker = new SecretMasker();
        using var setupHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(baseUrl),
            Timeout = TimeSpan.FromSeconds(15)
        };
        var setupClient = new OrderPulseApiClient(new ResilientHttpRequester(setupHttp, masker));

        // 1. Pre-flight health check & load test dataset provisioning
        var health = await setupClient.GetHealthAsync();
        if (!string.Equals(health.Status, "healthy", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine($"[OrderPulse.LoadTests] SUT is not healthy: {health}");
            return 1;
        }

        var adminTokens = await setupClient.LoginAsync(
            new QaLoginRequest(settings.BootstrapAdminEmail, settings.BootstrapAdminPassword));
        var adminClient = setupClient.WithToken(adminTokens.AccessToken);

        var runTag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var loadSkuA = await adminClient.CreateProductAsync(
            new QaCreateProductRequest($"LOAD-A-{runTag}", $"Load Test Item A {runTag}", 250.00m, "RUB", 100_000));
        var loadSkuB = await adminClient.CreateProductAsync(
            new QaCreateProductRequest($"LOAD-B-{runTag}", $"Load Test Item B {runTag}", 150.00m, "RUB", 100_000));

        var customerTokens = new List<string>(8);
        for (var i = 0; i < 8; i++)
        {
            var email = $"nbomber.{runTag.ToLowerInvariant()}.{i}@orderpulse.load";
            const string pwd = "LoadUser!2026#Secure";
            await setupClient.RegisterAsync(new QaRegisterRequest(email, pwd));
            var tok = await setupClient.LoginAsync(new QaLoginRequest(email, pwd));
            customerTokens.Add(tok.AccessToken);
        }

        // Pre-seed one order per user for deterministic idempotent replay checks under load
        var replayKeys = new string[customerTokens.Count];
        var orderPayloadJson = JsonSerializer.Serialize(new
        {
            items = new[]
            {
                new { product_id = loadSkuA.Id, quantity = 1 },
                new { product_id = loadSkuB.Id, quantity = 1 }
            },
            auto_fulfill = false
        });

        for (var i = 0; i < customerTokens.Count; i++)
        {
            replayKeys[i] = $"nbomber-replay-{runTag}-{i}";
            using var seedReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/orders")
            {
                Content = new StringContent(orderPayloadJson, Encoding.UTF8, "application/json")
            };
            seedReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", customerTokens[i]);
            seedReq.Headers.TryAddWithoutValidation("Idempotency-Key", replayKeys[i]);
            using var seedResp = await setupHttp.SendAsync(seedReq);
            seedResp.EnsureSuccessStatusCode();
        }

        using var loadHttp = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 64
        })
        {
            BaseAddress = new Uri(baseUrl),
            Timeout = TimeSpan.FromSeconds(5)
        };

        using var grpcChannel = GrpcChannel.ForAddress(grpcUrl, new GrpcChannelOptions
        {
            HttpHandler = new SocketsHttpHandler
            {
                EnableMultipleHttp2Connections = true
            }
        });
        var grpcClient = new InventoryService.InventoryServiceClient(grpcChannel);
        var batchGrpcReq = new BatchGetStockRequest();
        batchGrpcReq.ProductIds.Add(loadSkuA.Id.ToString("D"));
        batchGrpcReq.ProductIds.Add(loadSkuB.Id.ToString("D"));

        long orderSeq = 0;

        var catalogScenario = Scenario.Create("rest_get_products", async _ =>
        {
            using var resp = await loadHttp.GetAsync("/api/v1/products?limit=20");
            return resp.StatusCode == HttpStatusCode.OK
                ? Response.Ok(statusCode: "200")
                : Response.Fail(statusCode: ((int)resp.StatusCode).ToString());
        })
        .WithoutWarmUp()
        .WithLoadSimulations(Simulation.Inject(rate: 25, interval: TimeSpan.FromSeconds(1), during: TimeSpan.FromSeconds(durationSec)));

        var ordersScenario = Scenario.Create("rest_post_orders_idempotent", async _ =>
        {
            var seq = Interlocked.Increment(ref orderSeq);
            var userIdx = (int)(seq % customerTokens.Count);
            var isReplay = (seq % 4 == 0);
            var idemKey = isReplay ? replayKeys[userIdx] : $"nbomber-uniq-{runTag}-{seq}";

            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/orders")
            {
                Content = new StringContent(orderPayloadJson, Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", customerTokens[userIdx]);
            req.Headers.TryAddWithoutValidation("Idempotency-Key", idemKey);

            using var resp = await loadHttp.SendAsync(req);
            if (isReplay && resp.StatusCode == HttpStatusCode.OK)
            {
                return Response.Ok(statusCode: "200_replay");
            }

            if (!isReplay && resp.StatusCode == HttpStatusCode.Created)
            {
                return Response.Ok(statusCode: "201_created");
            }

            return Response.Fail(statusCode: ((int)resp.StatusCode).ToString());
        })
        .WithoutWarmUp()
        .WithLoadSimulations(Simulation.Inject(rate: 15, interval: TimeSpan.FromSeconds(1), during: TimeSpan.FromSeconds(durationSec)));

        var grpcScenario = Scenario.Create("grpc_batch_get_stock", async context =>
        {
            var token = customerTokens[(int)(context.InvocationNumber % customerTokens.Count)];
            var headers = new Metadata
            {
                { "authorization", $"Bearer {token}" }
            };

            var reply = await grpcClient.BatchGetStockAsync(batchGrpcReq, headers, deadline: DateTime.UtcNow.AddSeconds(4));
            return reply.Items.Count == 2
                ? Response.Ok(statusCode: "OK")
                : Response.Fail(statusCode: "INCOMPLETE_ITEMS");
        })
        .WithoutWarmUp()
        .WithLoadSimulations(Simulation.Inject(rate: 20, interval: TimeSpan.FromSeconds(1), during: TimeSpan.FromSeconds(durationSec)));

        var stats = NBomberRunner
            .RegisterScenarios(catalogScenario, ordersScenario, grpcScenario)
            .WithReportFolder("NBomberReports")
            .Run();

        var totalOk = stats.ScenarioStats.Sum(s => s.Ok.Request.Count);
        var totalFail = stats.ScenarioStats.Sum(s => s.Fail.Request.Count);
        var totalReq = totalOk + totalFail;
        var failRatio = totalReq > 0 ? (decimal)totalFail / totalReq : 1m;
        var maxP95 = stats.ScenarioStats.Length > 0
            ? stats.ScenarioStats.Max(s => s.Ok.Latency.Percent95)
            : 9999.0;

        Console.WriteLine("==========================================================");
        Console.WriteLine($"[SLA Gate] Total Requests : {totalReq}");
        Console.WriteLine($"[SLA Gate] Failed Requests: {totalFail} (FailRatio={failRatio:P2}, MaxAllowed=1.00%)");
        foreach (var scn in stats.ScenarioStats)
        {
            Console.WriteLine($"[SLA Gate] Scenario '{scn.ScenarioName}': Ok={scn.Ok.Request.Count}, Fail={scn.Fail.Request.Count}, P95={scn.Ok.Latency.Percent95:0.##}ms");
        }
        Console.WriteLine("==========================================================");

        if (totalReq == 0)
        {
            Console.Error.WriteLine("[SLA Gate] FAIL: 0 requests executed.");
            return 1;
        }

        if (failRatio > 0.01m)
        {
            Console.Error.WriteLine($"[SLA Gate] FAIL: FailRatio {failRatio:P2} exceeded 1.00% threshold.");
            return 1;
        }

        if (maxP95 > 800.0)
        {
            Console.Error.WriteLine($"[SLA Gate] FAIL: Max scenario P95 latency {maxP95:0.##}ms exceeded 800ms threshold.");
            return 1;
        }

        Console.WriteLine("[SLA Gate] PASS: All NBomber SLA gates satisfied.");
        return 0;
    }

    private static string? GetArg(string[] args, string key)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], key, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }
}
