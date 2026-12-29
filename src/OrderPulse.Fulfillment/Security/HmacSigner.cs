using System.Security.Cryptography;
using System.Text;

namespace OrderPulse.Fulfillment.Security;

public static class HmacSigner
{
    private const string Prefix = "sha256=";

    public static string ComputeSignature(string payload, string secret)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentException.ThrowIfNullOrEmpty(secret);

        var keyBytes = Encoding.UTF8.GetBytes(secret);
        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        var hash = HMACSHA256.HashData(keyBytes, payloadBytes);
        return Prefix + Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static bool VerifySignature(string payload, string secret, string? signatureHeader)
    {
        if (string.IsNullOrWhiteSpace(signatureHeader) ||
            string.IsNullOrEmpty(secret) ||
            !signatureHeader.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var expected = ComputeSignature(payload, secret);
        var expectedBytes = Encoding.ASCII.GetBytes(expected);
        var actualBytes = Encoding.ASCII.GetBytes(signatureHeader.Trim().ToLowerInvariant());
        return CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }
}
