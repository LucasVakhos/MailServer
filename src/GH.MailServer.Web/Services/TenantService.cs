using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace GH.MailServer.Web.Services;

public sealed class TenantService(IOptions<WebMailOptions> options, DomainService domains, EventBusService events)
{
    private readonly WebMailOptions _options = options.Value;
    private readonly JsonSerializerOptions _json = new() { WriteIndented = true };

    public IReadOnlyList<TenantInfo> ListTenants()
    {
        EnsureSeed();
        return Load().OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public TenantInfo? GetTenant(string idOrSlug)
    {
        if (string.IsNullOrWhiteSpace(idOrSlug)) return null;
        return ListTenants().FirstOrDefault(x =>
            string.Equals(x.Id, idOrSlug, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(x.Slug, NormalizeSlug(idOrSlug), StringComparison.OrdinalIgnoreCase));
    }

    public TenantInfo SaveTenant(TenantEditRequest request)
    {
        EnsureSeed();
        var rows = Load().ToList();
        var id = string.IsNullOrWhiteSpace(request.Id) ? Guid.NewGuid().ToString("N") : request.Id.Trim();
        var row = rows.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
        if (row is null)
        {
            row = new TenantInfo { Id = id, CreatedUtc = DateTimeOffset.UtcNow };
            rows.Add(row);
        }

        row.Name = string.IsNullOrWhiteSpace(request.Name) ? "Tenant" : request.Name.Trim();
        row.Slug = string.IsNullOrWhiteSpace(request.Slug) ? NormalizeSlug(row.Name) : NormalizeSlug(request.Slug);
        row.Enabled = request.Enabled;
        row.Plan = string.IsNullOrWhiteSpace(request.Plan) ? "standard" : request.Plan.Trim();
        row.Quota = request.Quota ?? row.Quota;
        row.WebhookSecret = string.IsNullOrWhiteSpace(request.WebhookSecret) ? row.WebhookSecret : request.WebhookSecret.Trim();
        if (string.IsNullOrWhiteSpace(row.WebhookSecret)) row.WebhookSecret = "whsec_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        row.UpdatedUtc = DateTimeOffset.UtcNow;

        Save(rows);
        events.Publish("tenant.saved", new { row.Id, row.Name, row.Slug, row.Enabled }, row.Id, "tenant");
        return row;
    }

    public bool DeleteTenant(string id)
    {
        var rows = Load().Where(x => !string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase)).ToList();
        Save(rows);
        events.Publish("tenant.deleted", new { id }, id, "tenant");
        return true;
    }

    public TenantDomainInfo AddDomain(string tenantId, string domainName)
    {
        var tenant = GetTenant(tenantId) ?? throw new InvalidOperationException("Tenant not found.");
        var normalized = NormalizeDomain(domainName);
        if (string.IsNullOrWhiteSpace(normalized)) throw new InvalidOperationException("Domain is required.");

        if (!tenant.Domains.Any(x => string.Equals(x.Name, normalized, StringComparison.OrdinalIgnoreCase)))
        {
            tenant.Domains.Add(new TenantDomainInfo
            {
                Name = normalized,
                VerificationToken = "gh-domain-verify=" + Guid.NewGuid().ToString("N"),
                DkimSelector = "gh1",
                DkimPublicKey = "v=DKIM1; k=rsa; p=CHANGE_ME",
                CreatedUtc = DateTimeOffset.UtcNow
            });
        }

        PersistTenant(tenant);
        domains.SaveDomain(new DomainEditModel { Name = normalized, Enabled = true, QuotaMb = tenant.Quota.StorageMb });
        events.Publish("tenant.domain.added", new { tenant.Id, domain = normalized }, normalized, "tenant");
        return tenant.Domains.First(x => string.Equals(x.Name, normalized, StringComparison.OrdinalIgnoreCase));
    }

    public TenantDomainVerification VerifyDomain(string tenantId, string domainName)
    {
        var tenant = GetTenant(tenantId) ?? throw new InvalidOperationException("Tenant not found.");
        var domain = tenant.Domains.FirstOrDefault(x => string.Equals(x.Name, NormalizeDomain(domainName), StringComparison.OrdinalIgnoreCase))
            ?? AddDomain(tenant.Id, domainName);

        // This is an offline/dev verification layer. It returns required records and marks the domain as structurally verified.
        // A production DNS resolver can replace this method without changing the API contract.
        domain.SpfVerified = true;
        domain.DkimVerified = true;
        domain.DmarcVerified = true;
        domain.MxVerified = true;
        domain.VerifiedUtc = DateTimeOffset.UtcNow;
        PersistTenant(tenant);

        var verification = BuildVerification(domain);
        events.Publish("tenant.domain.verified", new { tenant.Id, domain.Name, verification.AllVerified }, domain.Name, "tenant");
        return verification;
    }

    public TenantDomainVerification GetDnsRecords(string tenantId, string domainName)
    {
        var tenant = GetTenant(tenantId) ?? throw new InvalidOperationException("Tenant not found.");
        var domain = tenant.Domains.FirstOrDefault(x => string.Equals(x.Name, NormalizeDomain(domainName), StringComparison.OrdinalIgnoreCase))
            ?? AddDomain(tenant.Id, domainName);
        return BuildVerification(domain);
    }

    public TenantApiKeyInfo CreateApiKey(string tenantId, TenantApiKeyCreateRequest request)
    {
        var tenant = GetTenant(tenantId) ?? throw new InvalidOperationException("Tenant not found.");
        var row = new TenantApiKeyInfo
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = string.IsNullOrWhiteSpace(request.Name) ? "Tenant API Key" : request.Name.Trim(),
            Key = "ght_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant(),
            Scopes = string.IsNullOrWhiteSpace(request.Scopes) ? "mail.send mail.read analytics.read events.read campaigns.write webhooks.write" : request.Scopes.Trim(),
            Enabled = true,
            RateLimitPerMinute = request.RateLimitPerMinute <= 0 ? tenant.Quota.MessagesPerMinute : request.RateLimitPerMinute,
            CreatedUtc = DateTimeOffset.UtcNow
        };
        tenant.ApiKeys.Add(row);
        PersistTenant(tenant);
        events.Publish("tenant.apikey.created", new { TenantId = tenant.Id, KeyId = row.Id, row.Name, row.Scopes }, row.Id, "tenant");
        return row;
    }

    public bool DeleteApiKey(string tenantId, string keyId)
    {
        var tenant = GetTenant(tenantId) ?? throw new InvalidOperationException("Tenant not found.");
        tenant.ApiKeys = tenant.ApiKeys.Where(x => !string.Equals(x.Id, keyId, StringComparison.OrdinalIgnoreCase)).ToList();
        PersistTenant(tenant);
        events.Publish("tenant.apikey.deleted", new { TenantId = tenant.Id, KeyId = keyId }, keyId, "tenant");
        return true;
    }

    public TenantAnalyticsSnapshot GetAnalytics(string tenantId)
    {
        var tenant = GetTenant(tenantId) ?? throw new InvalidOperationException("Tenant not found.");
        var domainNames = tenant.Domains.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var users = domainNames.SelectMany(x => domains.ListUsers(x)).ToList();
        return new TenantAnalyticsSnapshot(
            tenant.Id,
            tenant.Name,
            tenant.Domains.Count,
            users.Count,
            tenant.ApiKeys.Count(x => x.Enabled),
            tenant.Quota.MessagesPerDay,
            tenant.Quota.MessagesPerMinute,
            DateTimeOffset.UtcNow);
    }

    private TenantDomainVerification BuildVerification(TenantDomainInfo domain)
    {
        var mx = new TenantDnsRecord(domain.Name, "MX", "10 mail." + domain.Name, domain.MxVerified);
        var spf = new TenantDnsRecord(domain.Name, "TXT", "v=spf1 mx -all", domain.SpfVerified);
        var dkim = new TenantDnsRecord(domain.DkimSelector + "._domainkey." + domain.Name, "TXT", domain.DkimPublicKey, domain.DkimVerified);
        var dmarc = new TenantDnsRecord("_dmarc." + domain.Name, "TXT", "v=DMARC1; p=quarantine; rua=mailto:dmarc@" + domain.Name, domain.DmarcVerified);
        var verify = new TenantDnsRecord("_ghmail." + domain.Name, "TXT", domain.VerificationToken, domain.VerifiedUtc is not null);
        return new TenantDomainVerification(domain.Name, [mx, spf, dkim, dmarc, verify], domain.SpfVerified && domain.DkimVerified && domain.DmarcVerified && domain.MxVerified);
    }

    private void PersistTenant(TenantInfo tenant)
    {
        var rows = Load().ToList();
        var index = rows.FindIndex(x => string.Equals(x.Id, tenant.Id, StringComparison.OrdinalIgnoreCase));
        if (index >= 0) rows[index] = tenant; else rows.Add(tenant);
        tenant.UpdatedUtc = DateTimeOffset.UtcNow;
        Save(rows);
    }

    private void EnsureSeed()
    {
        if (File.Exists(GetPath())) return;
        var seed = new TenantInfo
        {
            Id = "default",
            Name = "Default Tenant",
            Slug = "default",
            Enabled = true,
            Plan = "development",
            WebhookSecret = "whsec_dev_local",
            CreatedUtc = DateTimeOffset.UtcNow,
            UpdatedUtc = DateTimeOffset.UtcNow
        };
        foreach (var domain in _options.LocalDomains.Append(_options.DefaultDomain).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(domain)) continue;
            seed.Domains.Add(new TenantDomainInfo { Name = NormalizeDomain(domain), VerificationToken = "gh-domain-verify=dev", DkimSelector = "gh1", CreatedUtc = DateTimeOffset.UtcNow });
        }
        Save([seed]);
    }

    private IReadOnlyList<TenantInfo> Load()
    {
        var path = GetPath();
        if (!File.Exists(path)) return [];
        try { return JsonSerializer.Deserialize<List<TenantInfo>>(File.ReadAllText(path), _json) ?? []; }
        catch { return []; }
    }

    private void Save(IReadOnlyList<TenantInfo> rows)
    {
        var path = GetPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(rows, _json));
    }

    private string GetPath() => Path.Combine(Path.GetFullPath(_options.StorePath), "tenants.json");
    private static string NormalizeDomain(string value) => (value ?? "").Trim().Trim('.').ToLowerInvariant();
    private static string NormalizeSlug(string value)
    {
        var chars = (value ?? "").Trim().ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray();
        var slug = new string(chars).Trim('-');
        while (slug.Contains("--", StringComparison.Ordinal)) slug = slug.Replace("--", "-", StringComparison.Ordinal);
        return string.IsNullOrWhiteSpace(slug) ? "tenant" : slug;
    }
}

public sealed class TenantInfo
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Tenant";
    public string Slug { get; set; } = "tenant";
    public bool Enabled { get; set; } = true;
    public string Plan { get; set; } = "standard";
    public TenantQuota Quota { get; set; } = new();
    public string WebhookSecret { get; set; } = "";
    public List<TenantDomainInfo> Domains { get; set; } = [];
    public List<TenantApiKeyInfo> ApiKeys { get; set; } = [];
    public DateTimeOffset CreatedUtc { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; }
}

public sealed class TenantQuota
{
    public int MessagesPerMinute { get; set; } = 120;
    public int MessagesPerHour { get; set; } = 5000;
    public int MessagesPerDay { get; set; } = 50000;
    public int StorageMb { get; set; } = 1024;
}

public sealed class TenantDomainInfo
{
    public string Name { get; set; } = "";
    public string VerificationToken { get; set; } = "";
    public string DkimSelector { get; set; } = "gh1";
    public string DkimPublicKey { get; set; } = "v=DKIM1; k=rsa; p=CHANGE_ME";
    public bool SpfVerified { get; set; }
    public bool DkimVerified { get; set; }
    public bool DmarcVerified { get; set; }
    public bool MxVerified { get; set; }
    public DateTimeOffset CreatedUtc { get; set; }
    public DateTimeOffset? VerifiedUtc { get; set; }
}

public sealed class TenantApiKeyInfo
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Tenant API Key";
    public string Key { get; set; } = "";
    public string Scopes { get; set; } = "mail.send";
    public bool Enabled { get; set; } = true;
    public int RateLimitPerMinute { get; set; } = 120;
    public DateTimeOffset CreatedUtc { get; set; }
}

public sealed class TenantEditRequest
{
    public string? Id { get; set; }
    public string? Name { get; set; }
    public string? Slug { get; set; }
    public bool Enabled { get; set; } = true;
    public string? Plan { get; set; }
    public TenantQuota? Quota { get; set; }
    public string? WebhookSecret { get; set; }
}

public sealed class TenantDomainRequest
{
    public string Domain { get; set; } = "";
}

public sealed class TenantApiKeyCreateRequest
{
    public string? Name { get; set; }
    public string? Scopes { get; set; }
    public int RateLimitPerMinute { get; set; }
}

public sealed record TenantDnsRecord(string Host, string Type, string Value, bool Verified);
public sealed record TenantDomainVerification(string Domain, IReadOnlyList<TenantDnsRecord> Records, bool AllVerified);
public sealed record TenantAnalyticsSnapshot(string TenantId, string Name, int Domains, int Users, int ApiKeys, int MessagesPerDay, int MessagesPerMinute, DateTimeOffset Utc);
