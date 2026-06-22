using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace GH.MailServer.Web.Services.Security;

public class RefreshTokenService
{
    private readonly ConcurrentDictionary<string, RefreshTokenRecord> _tokens = new();

    public string Issue(string user)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _tokens[token] = new RefreshTokenRecord(user, DateTime.UtcNow.AddDays(7));
        return token;
    }

    public bool Validate(string? token, out string user)
    {
        user = string.Empty;

        if (string.IsNullOrWhiteSpace(token))
            return false;

        if (!_tokens.TryGetValue(token, out var data))
            return false;

        if (data.ExpiresUtc < DateTime.UtcNow)
        {
            _tokens.TryRemove(token, out _);
            return false;
        }

        user = data.User;
        return true;
    }

    public void Revoke(string token)
    {
        _tokens.TryRemove(token, out _);
    }

    private sealed record RefreshTokenRecord(string User, DateTime ExpiresUtc);
}
