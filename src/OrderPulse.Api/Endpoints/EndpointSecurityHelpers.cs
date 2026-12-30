using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using OrderPulse.Api.Errors;
using OrderPulse.Fulfillment.Contracts;

namespace OrderPulse.Api.Endpoints;

internal static class EndpointSecurityHelpers
{
    public static Guid GetRequiredUserId(ClaimsPrincipal principal)
    {
        var rawId = principal.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? principal.FindFirstValue("sub");

        if (!Guid.TryParse(rawId, out var userId))
        {
            throw DomainException.Unauthorized("UNAUTHORIZED", "Valid authenticated user claim is required.");
        }

        return userId;
    }

    public static (Guid UserId, string Role) GetRequiredUserAndRole(ClaimsPrincipal principal)
    {
        var userId = GetRequiredUserId(principal);
        var role = principal.FindFirstValue(ClaimTypes.Role)
            ?? principal.FindFirstValue("role")
            ?? UserRoles.Customer;

        return (userId, role);
    }

    public static bool FixedTimeStringEquals(string left, string right)
    {
        var leftBytes = Encoding.UTF8.GetBytes(left);
        var rightBytes = Encoding.UTF8.GetBytes(right);
        return CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }
}
