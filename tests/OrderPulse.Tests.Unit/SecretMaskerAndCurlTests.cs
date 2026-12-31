using System.Text;
using FluentAssertions;
using OrderPulse.QaFramework.Security;
using Xunit;

namespace OrderPulse.Tests.Unit;

public sealed class SecretMaskerAndCurlTests
{
    private const string SampleJwtTrailingHyphen =
        "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIiwibmFtZSI6IkpvaG4ifQ.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5-";

    [Fact]
    public void MaskJsonOrText_RedactsNestedSensitiveKeys_WhilePreservingSafeTokenType()
    {
        var masker = new SecretMasker();
        const string json = """
            {
              "access_token": "raw-access-val",
              "refresh_token": "raw-refresh-val",
              "token_type": "Bearer",
              "expires_in": 1800,
              "nested": {
                "password": "MySecretPassword!123",
                "webhook_signature": "sha256=abcdef",
                "items": [
                  { "api_key": "k-12345", "sku": "SKU-001" }
                ]
              }
            }
            """;

        var masked = masker.MaskJsonOrText(json);

        masked.Should().NotContain("raw-access-val");
        masked.Should().NotContain("raw-refresh-val");
        masked.Should().NotContain("MySecretPassword!123");
        masked.Should().NotContain("k-12345");
        masked.Should().Contain("\"token_type\": \"Bearer\"");
        masked.Should().Contain("\"sku\": \"SKU-001\"");
        masked.Should().Contain(SecretMasker.MaskPlaceholder);
    }

    [Fact]
    public void MaskText_RedactsJwtEndingWithHyphen_SignalRQueryToken_BearerBasic_UrlUserInfo_AndHmac()
    {
        var masker = new SecretMasker();
        masker.RegisterSecret("RegisteredDynamicSecret#42");
        var hmac = "sha256=" + new string('a', 64);

        var raw = string.Join(
            " | ",
            $"jwt={SampleJwtTrailingHyphen}",
            "ws://127.0.0.1:5000/hubs/orders?id=1&access_token=my_ws_query_jwt_value&transport=webSockets",
            "Authorization: Bearer super_secret_bearer_token_99",
            "Authorization: Basic dXNlcjpwYXNz",
            "amqp://orderpulse:rmq_secret_pass@localhost:5672/",
            $"X-OrderPulse-Signature: {hmac}",
            "leak=RegisteredDynamicSecret#42");

        var masked = masker.MaskText(raw);

        masked.Should().NotContain("eyJhbGci");
        masked.Should().NotContain("Qssw5-");
        masked.Should().NotContain("my_ws_query_jwt_value");
        masked.Should().NotContain("super_secret_bearer_token_99");
        masked.Should().NotContain("dXNlcjpwYXNz");
        masked.Should().NotContain("rmq_secret_pass");
        masked.Should().NotContain(new string('a', 64));
        masked.Should().NotContain("RegisteredDynamicSecret#42");
        masked.Should().Contain("access_token=***REDACTED***&transport=webSockets");
        masked.Should().Contain("amqp://orderpulse:***REDACTED***@localhost:5672/");
    }

    [Fact]
    public void MaskException_And_BuildMaskedCurl_NeverLeakCredentials()
    {
        var masker = new SecretMasker();
        masker.RegisterSecret("SuperSecretPass!99");
        var ex = new InvalidOperationException($"Failed connecting with password=SuperSecretPass!99 and token {SampleJwtTrailingHyphen}");
        masker.MaskException(ex).Should().NotContain("SuperSecretPass!99").And.NotContain("eyJhbGci");

        using var req = new HttpRequestMessage(
            HttpMethod.Post,
            "http://127.0.0.1:5000/api/v1/auth/login?access_token=secretQueryTok");
        req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {SampleJwtTrailingHyphen}");
        req.Headers.TryAddWithoutValidation("X-Internal-Secret", "internal-secret-value");
        const string body = "{\"email\":\"a@b.com\",\"password\":\"SuperSecretPass!99\"}";
        req.Content = new StringContent(body, Encoding.UTF8, "application/json");

        var curl = CurlBuilder.BuildMaskedCurl(req, body, masker);

        curl.Should().StartWith("curl -X POST ");
        curl.Should().NotContain("secretQueryTok");
        curl.Should().NotContain("eyJhbGci");
        curl.Should().NotContain("internal-secret-value");
        curl.Should().NotContain("SuperSecretPass!99");
        curl.Should().Contain(SecretMasker.MaskPlaceholder);
    }

    [Fact]
    public void IncompleteJson_DoesNotExposeUnregisteredCredentials()
    {
        const string truncated = """{"password":"not-registered","status":""";
        var masker = new SecretMasker();

        masker.MaskJsonOrText(truncated).Should().Be(SecretMasker.MaskPlaceholder);
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://localhost/login");
        CurlBuilder.BuildMaskedCurl(request, truncated, masker).Should().NotContain("not-registered");
    }
}
