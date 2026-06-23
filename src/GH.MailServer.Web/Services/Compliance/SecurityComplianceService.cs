using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GH.MailServer.Web.Services;
using Microsoft.Extensions.Options;

namespace GH.MailServer.Web.Services.Compliance;

public sealed class SecurityComplianceService
{
    private readonly WebMailOptions _options;
    private readonly JsonSerializerOptions _json = new() { WriteIndented = true };
    private readonly object _lock = new();

    public SecurityComplianceService(IOptions<WebMailOptions> options)
    {
        _options = options.Value;
        Directory.CreateDirectory(BasePath);
    }

    public SecurityOverview GetOverview(string? tenantId = null)
    {
        var tenant = CleanTenant(tenantId);
        return new SecurityOverview(
            tenant,
            LoadDlpRules(tenant).Count,
            LoadQuarantine(tenant).Count,
            LoadAudit(tenant).Count,
            LoadJournal(tenant).Count,
            LoadLegalHolds(tenant).Count,
            DateTimeOffset.UtcNow);
    }

    public IReadOnlyList<DlpRule> ListDlpRules(string? tenantId = null)
    {
        var tenant = CleanTenant(tenantId);
        var rules = LoadDlpRules(tenant);
        if (rules.Count > 0) return rules;

        rules = DefaultRules();
        SaveDlpRules(tenant, rules);
        return rules;
    }

    public DlpRule SaveDlpRule(string? tenantId, DlpRuleEditModel model)
    {
        var tenant = CleanTenant(tenantId);
        var rows = ListDlpRules(tenant).ToList();
        var row = new DlpRule(
            string.IsNullOrWhiteSpace(model.Id) ? Guid.NewGuid().ToString("N") : model.Id.Trim(),
            string.IsNullOrWhiteSpace(model.Name) ? "Custom DLP rule" : model.Name.Trim(),
            string.IsNullOrWhiteSpace(model.Pattern) ? "secret" : model.Pattern.Trim(),
            string.IsNullOrWhiteSpace(model.Action) ? "quarantine" : model.Action.Trim().ToLowerInvariant(),
            model.Enabled,
            Math.Clamp(model.Score, 1, 100));

        rows.RemoveAll(x => x.Id == row.Id);
        rows.Add(row);
        SaveDlpRules(tenant, rows);
        WriteAudit(tenant, "dlp.rule.saved", model.Actor ?? "api", row.Name, new { row.Id, row.Action });
        return row;
    }

    public DlpScanResult ScanDlp(string? tenantId, DlpScanRequest request)
    {
        var tenant = CleanTenant(tenantId);
        var text = string.Join('\n', request.Subject ?? "", request.PlainText ?? "", StripHtml(request.Html ?? ""));
        var findings = new List<DlpFinding>();

        foreach (var rule in ListDlpRules(tenant).Where(x => x.Enabled))
        {
            try
            {
                foreach (Match match in Regex.Matches(text, rule.Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250)))
                {
                    findings.Add(new DlpFinding(rule.Id, rule.Name, rule.Action, rule.Score, Redact(match.Value)));
                    break;
                }
            }
            catch (RegexMatchTimeoutException) { }
            catch (ArgumentException) { }
        }

        var attachmentFindings = request.Attachments.SelectMany(ScanAttachment).ToList();
        findings.AddRange(attachmentFindings.Select(x => new DlpFinding("attachment-risk", x.FileName, x.Action, x.Score, x.Reason)));

        var score = findings.Sum(x => x.Score);
        var decision = findings.Any(x => x.Action.Equals("block", StringComparison.OrdinalIgnoreCase)) ? "block" :
            findings.Any(x => x.Action.Equals("quarantine", StringComparison.OrdinalIgnoreCase)) ? "quarantine" :
            findings.Any(x => x.Action.Equals("encrypt", StringComparison.OrdinalIgnoreCase) || x.Action.Equals("forceencrypt", StringComparison.OrdinalIgnoreCase)) ? "encrypt" : "allow";

        var result = new DlpScanResult(tenant, decision, Math.Min(100, score), findings, DateTimeOffset.UtcNow);
        if (decision is "block" or "quarantine")
            AddQuarantine(tenant, new QuarantineItem(Guid.NewGuid().ToString("N"), request.MessageId ?? "manual", decision, result.RiskScore, JsonSerializer.Serialize(result), DateTimeOffset.UtcNow, false));

        WriteAudit(tenant, "dlp.scan", request.Actor ?? "api", request.MessageId ?? "manual", new { result.Decision, result.RiskScore, findings = findings.Count });
        return result;
    }

    public IReadOnlyList<AttachmentScanFinding> ScanAttachments(string? tenantId, AttachmentScanRequest request)
    {
        var tenant = CleanTenant(tenantId);
        var findings = request.Attachments.SelectMany(ScanAttachment).ToList();
        WriteAudit(tenant, "attachment.scan", request.Actor ?? "api", request.MessageId ?? "manual", new { findings = findings.Count });
        return findings;
    }

    public PgpEnvelope Encrypt(string? tenantId, CryptoRequest request)
    {
        var tenant = CleanTenant(tenantId);
        var key = GetOrCreateTenantKey(tenant);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var plain = Encoding.UTF8.GetBytes(request.Text ?? "");
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(key.Key, 16);
        aes.Encrypt(nonce, plain, cipher, tag, Encoding.UTF8.GetBytes(tenant));
        var envelope = new PgpEnvelope("GH-PGP-LITE", key.KeyId, Convert.ToBase64String(nonce), Convert.ToBase64String(tag), Convert.ToBase64String(cipher));
        WriteAudit(tenant, "crypto.encrypt", request.Actor ?? "api", key.KeyId, new { algorithm = envelope.Algorithm });
        return envelope;
    }

    public string Decrypt(string? tenantId, PgpEnvelope envelope, string? actor = null)
    {
        var tenant = CleanTenant(tenantId);
        var key = GetOrCreateTenantKey(tenant);
        if (!string.Equals(key.KeyId, envelope.KeyId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Tenant key does not match envelope KeyId.");

        var cipher = Convert.FromBase64String(envelope.CipherTextBase64);
        var plain = new byte[cipher.Length];
        using var aes = new AesGcm(key.Key, 16);
        aes.Decrypt(Convert.FromBase64String(envelope.NonceBase64), cipher, Convert.FromBase64String(envelope.TagBase64), plain, Encoding.UTF8.GetBytes(tenant));
        WriteAudit(tenant, "crypto.decrypt", actor ?? "api", key.KeyId, new { algorithm = envelope.Algorithm });
        return Encoding.UTF8.GetString(plain);
    }

    public TenantKeyInfo RotateKey(string? tenantId, string? actor = null)
    {
        var tenant = CleanTenant(tenantId);
        var key = new TenantKey(Guid.NewGuid().ToString("N"), RandomNumberGenerator.GetBytes(32), DateTimeOffset.UtcNow);
        SaveTenantKey(tenant, key);
        WriteAudit(tenant, "crypto.key.rotated", actor ?? "api", key.KeyId, new { key.CreatedUtc });
        return new TenantKeyInfo(tenant, key.KeyId, key.CreatedUtc);
    }

    public JournalEntry Journal(string? tenantId, JournalRequest request)
    {
        var tenant = CleanTenant(tenantId);
        var rows = LoadJournal(tenant).ToList();
        var id = string.IsNullOrWhiteSpace(request.MessageId) ? Guid.NewGuid().ToString("N") : request.MessageId.Trim();
        var hash = Sha256(request.RawEml ?? "");
        var row = new JournalEntry(id, hash, request.From ?? "", request.To ?? "", request.Subject ?? "", DateTimeOffset.UtcNow, request.RawEml ?? "");
        rows.RemoveAll(x => x.MessageId == row.MessageId);
        rows.Add(row);
        SaveJson(JournalPath(tenant), rows.Select(x => x with { RawEml = x.RawEml.Length > 4096 ? x.RawEml[..4096] : x.RawEml }).ToList());
        File.WriteAllText(Path.Combine(TenantPath(tenant), "journal", id + ".eml"), request.RawEml ?? "", Encoding.UTF8);
        WriteAudit(tenant, "journal.write", request.Actor ?? "api", id, new { row.Hash });
        return row with { RawEml = "" };
    }

    public IReadOnlyList<JournalEntry> ListJournal(string? tenantId = null)
    {
        var tenant = CleanTenant(tenantId);
        return LoadJournal(tenant).Select(x => x with { RawEml = "" }).OrderByDescending(x => x.CreatedUtc).Take(200).ToList();
    }

    public IReadOnlyList<QuarantineItem> ListQuarantine(string? tenantId = null) => LoadQuarantine(CleanTenant(tenantId)).OrderByDescending(x => x.CreatedUtc).ToList();

    public bool ReleaseQuarantine(string? tenantId, string id, string? actor = null)
    {
        var tenant = CleanTenant(tenantId);
        var rows = LoadQuarantine(tenant).ToList();
        var item = rows.FirstOrDefault(x => x.Id == id);
        if (item is null) return false;
        rows.RemoveAll(x => x.Id == id);
        rows.Add(item with { Released = true });
        SaveJson(QuarantinePath(tenant), rows);
        WriteAudit(tenant, "quarantine.release", actor ?? "api", id, new { item.MessageId });
        return true;
    }

    public IReadOnlyList<AuditEntry> ListAudit(string? tenantId = null, int take = 200) => LoadAudit(CleanTenant(tenantId)).OrderByDescending(x => x.CreatedUtc).Take(Math.Clamp(take, 1, 1000)).ToList();

    public IReadOnlyList<LegalHoldEntry> ListLegalHolds(string? tenantId = null) => LoadLegalHolds(CleanTenant(tenantId)).OrderByDescending(x => x.CreatedUtc).ToList();

    public LegalHoldEntry AddLegalHold(string? tenantId, LegalHoldRequest request)
    {
        var tenant = CleanTenant(tenantId);
        var rows = LoadLegalHolds(tenant).ToList();
        var row = new LegalHoldEntry(string.IsNullOrWhiteSpace(request.MessageId) ? Guid.NewGuid().ToString("N") : request.MessageId.Trim(), request.Reason ?? "manual", request.Actor ?? "api", DateTimeOffset.UtcNow);
        rows.RemoveAll(x => x.MessageId == row.MessageId);
        rows.Add(row);
        SaveJson(LegalHoldPath(tenant), rows);
        WriteAudit(tenant, "legalhold.add", request.Actor ?? "api", row.MessageId, new { row.Reason });
        return row;
    }

    public bool RemoveLegalHold(string? tenantId, string messageId, string? actor = null)
    {
        var tenant = CleanTenant(tenantId);
        var rows = LoadLegalHolds(tenant).ToList();
        var removed = rows.RemoveAll(x => x.MessageId == messageId) > 0;
        SaveJson(LegalHoldPath(tenant), rows);
        if (removed) WriteAudit(tenant, "legalhold.remove", actor ?? "api", messageId, new { ok = true });
        return removed;
    }

    public ZeroTrustDecision EvaluateZeroTrust(string? tenantId, ZeroTrustRequest request)
    {
        var tenant = CleanTenant(tenantId);
        var risk = 0;
        var reasons = new List<string>();
        if (string.IsNullOrWhiteSpace(request.Ip)) { risk += 10; reasons.Add("missing-ip"); }
        if (!string.IsNullOrWhiteSpace(request.Country) && request.Country.Length == 2 && !string.Equals(request.Country, "NL", StringComparison.OrdinalIgnoreCase)) { risk += 15; reasons.Add("foreign-country"); }
        if (string.IsNullOrWhiteSpace(request.DeviceId)) { risk += 20; reasons.Add("unknown-device"); }
        if (request.SessionAgeMinutes > 720) { risk += 20; reasons.Add("old-session"); }
        if (request.AdminAction) { risk += 20; reasons.Add("admin-action"); }
        var decision = risk >= 50 ? "deny" : risk >= 30 ? "challenge" : "allow";
        var row = new ZeroTrustDecision(tenant, decision, risk, reasons, DateTimeOffset.UtcNow);
        WriteAudit(tenant, "zerotrust.evaluate", request.Actor ?? "api", decision, new { risk, reasons });
        return row;
    }

    private IEnumerable<AttachmentScanFinding> ScanAttachment(AttachmentScanItem item)
    {
        var file = item.FileName ?? "attachment.bin";
        var lower = file.ToLowerInvariant();
        var risky = new[] { ".exe", ".js", ".vbs", ".scr", ".bat", ".cmd", ".ps1", ".jar", ".msi" };
        if (risky.Any(lower.EndsWith)) yield return new AttachmentScanFinding(file, "dangerous-extension", "quarantine", 80, Sha256(item.Base64 ?? ""));
        if (Regex.IsMatch(lower, @"\.(pdf|docx|xlsx|jpg|png)\.(exe|js|vbs|scr|bat|cmd|ps1)$", RegexOptions.IgnoreCase)) yield return new AttachmentScanFinding(file, "double-extension", "block", 90, Sha256(item.Base64 ?? ""));
        if (lower.EndsWith(".zip") || lower.EndsWith(".7z") || lower.EndsWith(".rar")) yield return new AttachmentScanFinding(file, "archive-needs-sandbox", "review", 35, Sha256(item.Base64 ?? ""));
    }

    private void AddQuarantine(string tenant, QuarantineItem item)
    {
        var rows = LoadQuarantine(tenant).ToList();
        rows.Add(item);
        SaveJson(QuarantinePath(tenant), rows);
    }

    private void WriteAudit(string tenant, string action, string actor, string target, object? details)
    {
        var rows = LoadAudit(tenant).ToList();
        rows.Add(new AuditEntry(Guid.NewGuid().ToString("N"), tenant, action, actor, target, details is null ? "{}" : JsonSerializer.Serialize(details, _json), DateTimeOffset.UtcNow));
        SaveJson(AuditPath(tenant), rows.TakeLast(5000).ToList());
    }

    private TenantKey GetOrCreateTenantKey(string tenant)
    {
        var path = KeyPath(tenant);
        if (File.Exists(path))
        {
            var stored = LoadJson<TenantKeyStored>(path) ?? new TenantKeyStored("", "", DateTimeOffset.MinValue);
            if (!string.IsNullOrWhiteSpace(stored.KeyId) && !string.IsNullOrWhiteSpace(stored.KeyBase64))
                return new TenantKey(stored.KeyId, Convert.FromBase64String(stored.KeyBase64), stored.CreatedUtc);
        }
        var key = new TenantKey(Guid.NewGuid().ToString("N"), RandomNumberGenerator.GetBytes(32), DateTimeOffset.UtcNow);
        SaveTenantKey(tenant, key);
        return key;
    }

    private void SaveTenantKey(string tenant, TenantKey key) => SaveJson(KeyPath(tenant), new TenantKeyStored(key.KeyId, Convert.ToBase64String(key.Key), key.CreatedUtc));

    private List<DlpRule> LoadDlpRules(string tenant) => LoadJson<List<DlpRule>>(DlpRulesPath(tenant)) ?? [];
    private void SaveDlpRules(string tenant, IReadOnlyList<DlpRule> rows) => SaveJson(DlpRulesPath(tenant), rows);
    private List<QuarantineItem> LoadQuarantine(string tenant) => LoadJson<List<QuarantineItem>>(QuarantinePath(tenant)) ?? [];
    private List<AuditEntry> LoadAudit(string tenant) => LoadJson<List<AuditEntry>>(AuditPath(tenant)) ?? [];
    private List<JournalEntry> LoadJournal(string tenant) => LoadJson<List<JournalEntry>>(JournalPath(tenant)) ?? [];
    private List<LegalHoldEntry> LoadLegalHolds(string tenant) => LoadJson<List<LegalHoldEntry>>(LegalHoldPath(tenant)) ?? [];

    private T? LoadJson<T>(string path)
    {
        lock (_lock)
        {
            if (!File.Exists(path)) return default;
            try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path, Encoding.UTF8), _json); }
            catch { return default; }
        }
    }

    private void SaveJson<T>(string path, T value)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(value, _json), Encoding.UTF8);
        }
    }

    private string BasePath => Path.Combine(Path.GetFullPath(_options.StorePath), "security-compliance");
    private string TenantPath(string tenant)
    {
        var path = Path.Combine(BasePath, CleanTenant(tenant));
        Directory.CreateDirectory(path);
        Directory.CreateDirectory(Path.Combine(path, "journal"));
        return path;
    }
    private string DlpRulesPath(string tenant) => Path.Combine(TenantPath(tenant), "dlp-rules.json");
    private string QuarantinePath(string tenant) => Path.Combine(TenantPath(tenant), "quarantine.json");
    private string AuditPath(string tenant) => Path.Combine(TenantPath(tenant), "audit.json");
    private string JournalPath(string tenant) => Path.Combine(TenantPath(tenant), "journal.json");
    private string LegalHoldPath(string tenant) => Path.Combine(TenantPath(tenant), "legal-hold.json");
    private string KeyPath(string tenant) => Path.Combine(TenantPath(tenant), "tenant-key.json");

    private static string CleanTenant(string? tenantId) => string.IsNullOrWhiteSpace(tenantId) ? "default" : string.Concat(tenantId.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.'));
    private static string Sha256(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static string StripHtml(string html) => Regex.Replace(html, "<.*?>", " ");
    private static string Redact(string value) => value.Length <= 4 ? "****" : value[..2] + new string('*', Math.Min(12, value.Length - 4)) + value[^2..];

    private static List<DlpRule> DefaultRules() =>
    [
        new("credit-card", "Credit card", @"\b(?:\d[ -]*?){13,19}\b", "quarantine", true, 45),
        new("iban", "IBAN", @"\b[A-Z]{2}\d{2}[A-Z0-9]{11,30}\b", "quarantine", true, 40),
        new("api-key", "API key / token", @"\b(?:api[_-]?key|token|secret|password)\s*[:=]\s*[^\s]{8,}\b", "block", true, 70),
        new("passport", "Passport-like number", @"\b(?:passport|паспорт)\s*[:#№]?\s*[A-ZА-Я0-9 -]{6,}\b", "quarantine", true, 35),
        new("private-key", "Private key", "-----BEGIN (RSA |EC |OPENSSH |)PRIVATE KEY-----", "block", true, 90)
    ];

    private sealed record TenantKey(string KeyId, byte[] Key, DateTimeOffset CreatedUtc);
    private sealed record TenantKeyStored(string KeyId, string KeyBase64, DateTimeOffset CreatedUtc);
}

public sealed record SecurityOverview(string TenantId, int DlpRuleCount, int QuarantineCount, int AuditCount, int JournalCount, int LegalHoldCount, DateTimeOffset Utc);
public sealed record DlpRule(string Id, string Name, string Pattern, string Action, bool Enabled, int Score);
public sealed record DlpFinding(string RuleId, string RuleName, string Action, int Score, string Sample);
public sealed record DlpScanResult(string TenantId, string Decision, int RiskScore, IReadOnlyList<DlpFinding> Findings, DateTimeOffset Utc);
public sealed record AttachmentScanFinding(string FileName, string Reason, string Action, int Score, string Sha256);
public sealed record PgpEnvelope(string Algorithm, string KeyId, string NonceBase64, string TagBase64, string CipherTextBase64);
public sealed record TenantKeyInfo(string TenantId, string KeyId, DateTimeOffset CreatedUtc);
public sealed record QuarantineItem(string Id, string MessageId, string Reason, int RiskScore, string DetailsJson, DateTimeOffset CreatedUtc, bool Released);
public sealed record AuditEntry(string Id, string TenantId, string Action, string Actor, string Target, string DetailsJson, DateTimeOffset CreatedUtc);
public sealed record JournalEntry(string MessageId, string Hash, string From, string To, string Subject, DateTimeOffset CreatedUtc, string RawEml);
public sealed record LegalHoldEntry(string MessageId, string Reason, string Actor, DateTimeOffset CreatedUtc);
public sealed record ZeroTrustDecision(string TenantId, string Decision, int RiskScore, IReadOnlyList<string> Reasons, DateTimeOffset Utc);

public sealed class DlpRuleEditModel
{
    public string? Id { get; set; }
    public string? Name { get; set; }
    public string? Pattern { get; set; }
    public string? Action { get; set; }
    public bool Enabled { get; set; } = true;
    public int Score { get; set; } = 40;
    public string? Actor { get; set; }
}

public sealed class DlpScanRequest
{
    public string? TenantId { get; set; }
    public string? MessageId { get; set; }
    public string? Subject { get; set; }
    public string? PlainText { get; set; }
    public string? Html { get; set; }
    public string? Actor { get; set; }
    public List<AttachmentScanItem> Attachments { get; set; } = [];
}

public sealed class AttachmentScanRequest
{
    public string? TenantId { get; set; }
    public string? MessageId { get; set; }
    public string? Actor { get; set; }
    public List<AttachmentScanItem> Attachments { get; set; } = [];
}

public sealed class AttachmentScanItem
{
    public string? FileName { get; set; }
    public string? Base64 { get; set; }
}

public sealed class CryptoRequest
{
    public string? TenantId { get; set; }
    public string? Text { get; set; }
    public string? Actor { get; set; }
}

public sealed class CryptoDecryptRequest
{
    public string? TenantId { get; set; }
    public string? Actor { get; set; }
    public PgpEnvelope Envelope { get; set; } = new("GH-PGP-LITE", "", "", "", "");
}

public sealed class JournalRequest
{
    public string? TenantId { get; set; }
    public string? MessageId { get; set; }
    public string? From { get; set; }
    public string? To { get; set; }
    public string? Subject { get; set; }
    public string? RawEml { get; set; }
    public string? Actor { get; set; }
}

public sealed class LegalHoldRequest
{
    public string? TenantId { get; set; }
    public string? MessageId { get; set; }
    public string? Reason { get; set; }
    public string? Actor { get; set; }
}

public sealed class ZeroTrustRequest
{
    public string? TenantId { get; set; }
    public string? Actor { get; set; }
    public string? Ip { get; set; }
    public string? Country { get; set; }
    public string? DeviceId { get; set; }
    public int SessionAgeMinutes { get; set; }
    public bool AdminAction { get; set; }
}
