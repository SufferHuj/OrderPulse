using System.Net;
using Microsoft.OpenApi.Readers;
using NJsonSchema.Validation;
using OrderPulse.QaFramework.Api;
using OrderPulse.QaFramework.Http;
using OrderPulse.QaFramework.Security;

namespace OrderPulse.QaFramework.OpenApi;

internal static class OpenApiSchemaExtractor
{
    private static readonly string[] JsonMediaTypes = { "application/json", "application/problem+json", "text/json" };

    public static NJsonSchema.JsonSchema ExtractResponseSchema(string swaggerJson, string pathTemplate, string httpMethod, int statusCode)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(swaggerJson);
        var root = doc.RootElement;

        if (!root.TryGetProperty("paths", out var paths) ||
            !paths.TryGetProperty(pathTemplate, out var pathElement) ||
            !pathElement.TryGetProperty(httpMethod.ToLowerInvariant(), out var opElement) ||
            !opElement.TryGetProperty("responses", out var responses) ||
            !responses.TryGetProperty(statusCode.ToString(), out var respElement))
        {
            throw new InvalidOperationException(
                $"OpenAPI specification does not define {httpMethod.ToUpperInvariant()} {pathTemplate} -> {statusCode}.");
        }

        if (!respElement.TryGetProperty("content", out var content))
        {
            throw new InvalidOperationException(
                $"OpenAPI response {httpMethod.ToUpperInvariant()} {pathTemplate} -> {statusCode} has no content schema.");
        }

        System.Text.Json.JsonElement schemaElem = default;
        var found = false;
        foreach (var mediaType in JsonMediaTypes)
        {
            if (content.TryGetProperty(mediaType, out var mediaElem) && mediaElem.TryGetProperty("schema", out schemaElem))
            {
                found = true;
                break;
            }
        }

        if (!found)
        {
            throw new InvalidOperationException(
                $"OpenAPI response {httpMethod.ToUpperInvariant()} {pathTemplate} -> {statusCode} has no JSON schema.");
        }

        var standaloneJson = BuildStandaloneJsonSchema(root, schemaElem);
        return NJsonSchema.JsonSchema.FromJsonAsync(standaloneJson).GetAwaiter().GetResult();
    }

    private static string BuildStandaloneJsonSchema(System.Text.Json.JsonElement openApiRoot, System.Text.Json.JsonElement targetSchema)
    {
        var schemaNode = System.Text.Json.Nodes.JsonNode.Parse(targetSchema.GetRawText())!.AsObject();
        if (openApiRoot.TryGetProperty("components", out var components))
        {
            schemaNode["components"] = System.Text.Json.Nodes.JsonNode.Parse(components.GetRawText());
        }

        return schemaNode.ToJsonString();
    }
}

public sealed record OpenApiSpecSummary(
    string Title,
    string Version,
    IReadOnlyList<string> Paths,
    IReadOnlyList<string> DiagnosticErrors);

public sealed class OpenApiContractValidator
{
    private static readonly HttpStatusCode[] ExpectedOk = { HttpStatusCode.OK };
    private static readonly HttpStatusCode[] ExpectedClientErrorStatuses =
    {
        HttpStatusCode.BadRequest,
        HttpStatusCode.Unauthorized,
        HttpStatusCode.UnprocessableEntity
    };

    private readonly OrderPulseApiClient _apiClient;
    private readonly SecretMasker _masker;
    private string? _cachedSwaggerJson;

    public OpenApiContractValidator(OrderPulseApiClient apiClient)
    {
        _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
        _masker = apiClient.Masker;
    }

    public async Task<OpenApiSpecSummary> LoadAndVerifyDocumentAsync(CancellationToken ct = default)
    {
        var raw = await _apiClient.RawAsync(
            HttpMethod.Get,
            "/swagger/v1/swagger.json",
            expectedStatuses: ExpectedOk,
            ct: ct);

        _cachedSwaggerJson = raw.RawBody;

        var reader = new OpenApiStringReader();
        var openApiDoc = reader.Read(raw.RawBody, out var diagnostic);
        var errors = diagnostic.Errors.Select(e => $"{e.Pointer}: {e.Message}").ToList();
        var paths = openApiDoc.Paths.Keys.OrderBy(p => p, StringComparer.Ordinal).ToList();

        return new OpenApiSpecSummary(
            openApiDoc.Info?.Title ?? string.Empty,
            openApiDoc.Info?.Version ?? string.Empty,
            paths,
            errors);
    }

    public async Task ValidateResponseAgainstOpenApiAsync(
        string pathTemplate,
        HttpMethod method,
        QaHttpResponse actualResponse,
        CancellationToken ct = default)
    {
        if (_cachedSwaggerJson is null)
        {
            await LoadAndVerifyDocumentAsync(ct);
        }

        var schema = OpenApiSchemaExtractor.ExtractResponseSchema(
            _cachedSwaggerJson!,
            pathTemplate,
            method.Method,
            (int)actualResponse.StatusCode);

        var validator = new JsonSchemaValidator();
        var errors = validator.Validate(actualResponse.RawBody, schema);
        if (errors.Count > 0)
        {
            var formatted = errors.Select(e => $"{e.Path} ({e.Kind})").ToList();
            throw new ContractValidationException(
                $"OpenAPI:{method.Method} {pathTemplate} ({(int)actualResponse.StatusCode})",
                formatted,
                actualResponse.RawBody,
                _masker);
        }
    }

    public async Task AssertNoServerErrorsOnBoundaryPayloadsAsync(
        OrderPulseApiClient authenticatedClient,
        CancellationToken ct = default)
    {
        var cases = new (HttpMethod Method, string Path, string? RawJson)[]
        {
            (HttpMethod.Post, "/api/v1/auth/register", "{}"),
            (HttpMethod.Post, "/api/v1/auth/register", "{\"email\":\"not-an-email\",\"password\":\"short\"}"),
            (HttpMethod.Post, "/api/v1/auth/register", "{malformed-json"),
            (HttpMethod.Post, "/api/v1/auth/login", "{\"email\":\"\",\"password\":\"\"}"),
            (HttpMethod.Post, "/api/v1/orders", "{\"items\":[]}"),
            (HttpMethod.Post, "/api/v1/orders", "{\"items\":[{\"product_id\":\"00000000-0000-0000-0000-000000000000\",\"quantity\":-5}]}"),
            (HttpMethod.Post, "/api/v1/orders", "[1,2,3]"),
            (HttpMethod.Get, "/api/v1/products?limit=-100&offset=-50", null),
            (HttpMethod.Get, "/api/v1/orders?limit=999999&offset=-1", null)
        };

        foreach (var (method, path, rawJson) in cases)
        {
            var response = await authenticatedClient.RawAsync(method, path, rawJson, ct: ct);
            if ((int)response.StatusCode >= 500)
            {
                throw new UnexpectedStatusException(
                    response.StatusCode,
                    ExpectedClientErrorStatuses,
                    path,
                    response.RawBody,
                    _masker);
            }
        }
    }
}
