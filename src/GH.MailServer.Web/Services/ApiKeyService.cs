using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace GH.MailServer.Web.Services;

public sealed class ApiKeyService
{
    private readonly WebMailOptions _options;
    private readonly TenantService _tenants;
    private readonly JsonSerializerOptions _json = new() { WriteIndented = true };
    private readonly ConcurrentDictionary<string, RateBucket> _rate = new();

    public ApiKeyService(IOptions<WebMailOptions> options, TenantService tenants)
    {
        _options = options.Value;
        _tenants = tenants;
        EnsureSeedFile();
    }

    public ApiAuthResult Require(HttpContext context, string scope)
    {
        var key = ReadKey(context);
        if (string.IsNullOrWhiteSpace(key)) return ApiAuthResult.Fail("API key is missing.", StatusCodes.Status401Unauthorized);

        var row = ListKeys().FirstOrDefault(x => x.Enabled && ConstantTimeEquals(x.Key, key));
        if (row is null) return ApiAuthResult.Fail("API key is invalid.", StatusCodes.Status401Unauthorized);
        if (!row.HasScope(scope)) return ApiAuthResult.Fail($"Scope '{scope}' is required.", StatusCodes.Status403Forbidden);
        if (!CheckRateLimit(row.Id, row.RateLimitPerMinute)) return ApiAuthResult.Fail("Rate limit exceeded.", StatusCodes.Status429TooManyRequests);

        return ApiAuthResult.Ok(row);
    }

    public ApiAuthResult RequireTenant(HttpContext context, string scope)
    {
        var key = ReadKey(context);
        if (string.IsNullOrWhiteSpace(key)) return ApiAuthResult.Fail("API key is missing.", StatusCodes.Status401Unauthorized);

        foreach (var tenant in _tenants.ListTenants().Where(x => x.Enabled))
        {
            var row = tenant.ApiKeys.FirstOrDefault(x => x.Enabled && ConstantTimeEquals(x.Key, key));
            if (row is null) continue;
            if (!HasScope(row.Scopes, scope)) return ApiAuthResult.Fail($"Scope '{scope}' is required.", StatusCodes.Status403Forbidden);
            if (!CheckRateLimit($"tenant:{tenant.Id}:{row.Id}", row.RateLimitPerMinute)) return ApiAuthResult.Fail("Rate limit exceeded.", StatusCodes.Status429TooManyRequests);
            return ApiAuthResult.OkTenant(tenant.Id, tenant.Slug, row.Id, row.Name, row.Scopes, row.RateLimitPerMinute);
        }

        var system = Require(context, scope);
        return system.Success ? system with { TenantId = "system", TenantSlug = "system" } : system;
    }

    public IReadOnlyList<ApiKeyRow> ListKeys()
    {
        var path = GetPath();
        if (!File.Exists(path)) return [];
        try { return JsonSerializer.Deserialize<List<ApiKeyRow>>(File.ReadAllText(path, Encoding.UTF8), _json) ?? []; }
        catch { return []; }
    }

    public ApiKeyRow Create(string name, string scopes, int perMinute = 120)
    {
        var rows = ListKeys().ToList();
        var row = new ApiKeyRow(
            Guid.NewGuid().ToString("N"),
            string.IsNullOrWhiteSpace(name) ? "API Key" : name.Trim(),
            "gh_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant(),
            scopes,
            true,
            Math.Clamp(perMinute, 1, 10000),
            DateTimeOffset.UtcNow);
        rows.Add(row);
        Save(rows);
        return row;
    }

    public bool Delete(string id)
    {
        var rows = ListKeys().Where(x => x.Id != id).ToList();
        Save(rows);
        return true;
    }

    private void EnsureSeedFile()
    {
        var path = GetPath();
        if (File.Exists(path)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var seed = new ApiKeyRow(
            Guid.NewGuid().ToString("N"),
            "Local development key",
            "dev-local-key",
            "mail.send mail.read contacts.read contacts.write calendar.read calendar.write queue.read bounces.read stats.read analytics.read webhooks.write admin",
            true,
            300,
            DateTimeOffset.UtcNow);
        Save([seed]);
    }

    private void Save(IReadOnlyList<ApiKeyRow> rows)
    {
        var path = GetPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(rows, _json), Encoding.UTF8);
    }

    private string GetPath() => Path.Combine(Path.GetFullPath(_options.StorePath), "api-keys.json");

    private static string ReadKey(HttpContext context)
    {
        if (context.Request.Headers.TryGetValue("X-Api-Key", out var apiKey)) return apiKey.ToString().Trim();
        var auth = context.Request.Headers.Authorization.ToString();
        const string bearer = "Bearer ";
        return auth.StartsWith(bearer, StringComparison.OrdinalIgnoreCase) ? auth[bearer.Length..].Trim() : "";
    }

    private bool CheckRateLimit(string bucketId, int limitPerMinute)
    {
        var now = DateTimeOffset.UtcNow;
        var bucket = _rate.GetOrAdd(bucketId, _ => new RateBucket(now, 0));
        lock (bucket)
        {
            if (now - bucket.WindowStart > TimeSpan.FromMinutes(1))
            {
                bucket.WindowStart = now;
                bucket.Count = 0;
            }
            bucket.Count++;
            return bucket.Count <= limitPerMinute;
        }
    }

    public static bool HasScope(string scopes, string scope)
    {
        var parts = scopes.Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Contains("admin", StringComparer.OrdinalIgnoreCase) || parts.Contains(scope, StringComparer.OrdinalIgnoreCase);
    }

    private static bool ConstantTimeEquals(string a, string b)
    {
        var aa = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        return aa.Length == bb.Length && CryptographicOperations.FixedTimeEquals(aa, bb);
    }

    private sealed class RateBucket(DateTimeOffset windowStart, int count)
    {
        public DateTimeOffset WindowStart { get; set; } = windowStart;
        public int Count { get; set; } = count;
    }
}

public sealed record ApiAuthResult(bool Success, ApiKeyRow? Key, string Error, int StatusCode)
{
    public string TenantId { get; init; } = "";
    public string TenantSlug { get; init; } = "";
    public string TenantKeyId { get; init; } = "";
    public string TenantKeyName { get; init; } = "";
    public string TenantScopes { get; init; } = "";
    public int RateLimitPerMinute { get; init; }

    public static ApiAuthResult Ok(ApiKeyRow key) => new(true, key, "", StatusCodes.Status200OK) { RateLimitPerMinute = key.RateLimitPerMinute };
    public static ApiAuthResult OkTenant(string tenantId, string tenantSlug, string keyId, string keyName, string scopes, int rateLimitPerMinute)
        => new(true, null, "", StatusCodes.Status200OK) { TenantId = tenantId, TenantSlug = tenantSlug, TenantKeyId = keyId, TenantKeyName = keyName, TenantScopes = scopes, RateLimitPerMinute = rateLimitPerMinute };
    public static ApiAuthResult Fail(string error, int statusCode) => new(false, null, error, statusCode);
}

public sealed record ApiKeyRow(string Id, string Name, string Key, string Scopes, bool Enabled, int RateLimitPerMinute, DateTimeOffset CreatedUtc)
{
    public bool HasScope(string scope) => ApiKeyService.HasScope(Scopes, scope);
}
