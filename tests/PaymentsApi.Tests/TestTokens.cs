using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace PaymentsApi.Tests;

/// <summary>
/// Issues access tokens shaped like Entra ID v2 app-only tokens ("azp", "roles"), signed with a test key.
/// The API is configured to trust this key in tests; in production it trusts the Entra ID signing keys.
/// </summary>
public static class TestTokens
{
    public const string Issuer = "https://test-issuer.local/";
    public const string Audience = "api://payments-test";
    public const string Read = "Payments.Read";
    public const string Write = "Payments.Write";

    public static readonly SymmetricSecurityKey Key =
        new(Encoding.UTF8.GetBytes("test-signing-key-test-signing-key-0123456789"));

    public static string Create(
        string? clientId,
        string[]? roles = null,
        string? issuer = null,
        string? audience = null,
        DateTime? expires = null,
        SecurityKey? key = null)
    {
        var claims = new List<Claim> { new("ver", "2.0") };
        if (clientId is not null) claims.Add(new Claim("azp", clientId));
        foreach (var role in roles ?? [Read, Write]) claims.Add(new Claim("roles", role));

        var now = DateTime.UtcNow;
        var expiry = expires ?? now.AddHours(1);
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = issuer ?? Issuer,
            Audience = audience ?? Audience,
            Subject = new ClaimsIdentity(claims),
            NotBefore = expiry < now ? expiry.AddHours(-1) : now.AddMinutes(-1),
            Expires = expiry,
            SigningCredentials = new SigningCredentials(key ?? Key, SecurityAlgorithms.HmacSha256)
        };
        return new JsonWebTokenHandler().CreateToken(descriptor);
    }
}
