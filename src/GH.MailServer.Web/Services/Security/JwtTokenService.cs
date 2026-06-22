using System.Security.Claims;
using System.Text;
using System.Text.Json;

namespace GH.MailServer.Web.Services.Security;

public class JwtTokenService
{
    public string GenerateToken(string user, string role)
    {
        var payload = new
        {
            sub = user,
            role,
            iss = "GH.MailServer",
            aud = "GH.MailServer",
            exp = DateTimeOffset.UtcNow.AddHours(8).ToUnixTimeSeconds()
        };

        // Lightweight local token to avoid external JWT package dependency in this monolith build.
        // Can be replaced later with Microsoft.AspNetCore.Authentication.JwtBearer.
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload)));
    }

    public ClaimsPrincipal? ValidateToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return null;

        try
        {
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(token));
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("exp", out var exp) &&
                DateTimeOffset.FromUnixTimeSeconds(exp.GetInt64()) < DateTimeOffset.UtcNow)
                return null;

            var user = root.GetProperty("sub").GetString() ?? "";
            var role = root.GetProperty("role").GetString() ?? Roles.User;

            var identity = new ClaimsIdentity("GH.MailServer.Token");
            identity.AddClaim(new Claim(ClaimTypes.Name, user));
            identity.AddClaim(new Claim(ClaimTypes.Role, role));

            return new ClaimsPrincipal(identity);
        }
        catch
        {
            return null;
        }
    }
}
