using System.Text.Json;
using System.Security.Claims;

namespace PilotFlow.Api.Authentication;

internal static class ScoringAdminRole
{
    internal const string Name = "scoring-admin";
    private const string Client = "pilot-flow-api";

    internal static bool IsAssigned(ClaimsPrincipal principal)
    {
        var claim = principal.FindFirst("resource_access")?.Value;
        if (claim is null) return false;

        try
        {
            using var json = JsonDocument.Parse(claim);
            var access = json.RootElement;
            return access.ValueKind == JsonValueKind.Object
                && access.TryGetProperty(Client, out var client) && client.ValueKind == JsonValueKind.Object
                && client.TryGetProperty("roles", out var roles) && roles.ValueKind == JsonValueKind.Array
                && roles.EnumerateArray().Any(role => role.ValueKind == JsonValueKind.String && role.ValueEquals(Name));
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
