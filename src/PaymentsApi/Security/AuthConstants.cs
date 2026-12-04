using System.Security.Claims;

namespace PaymentsApi.Security;

public static class AuthConstants
{
    public const string ReadPolicy = "PaymentsRead";
    public const string WritePolicy = "PaymentsWrite";

    // App roles defined on the API's app registration in Entra ID (see docs/entra-setup.md).
    public const string ReadRole = "Payments.Read";
    public const string WriteRole = "Payments.Write";

    public const string RolesClaim = "roles";
}

public static class ClientIdentity
{
    /// <summary>
    /// The calling application. In an Entra ID access token issued with the client-credentials flow
    /// this is the "azp" claim (v2 tokens) or "appid" (v1 tokens). It is never taken from the request.
    /// </summary>
    public static string? GetClientId(ClaimsPrincipal user)
    {
        var id = user.FindFirst("azp")?.Value ?? user.FindFirst("appid")?.Value;
        return string.IsNullOrWhiteSpace(id) || id.Length > 64 ? null : id;
    }
}
