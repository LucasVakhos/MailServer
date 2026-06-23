using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GH.MailServer.Web.Services;

public sealed class ComplianceLayerService
{
    private readonly List<AuditLogEntry> _audit = [];
    private readonly List<RetentionPolicy> _policies = [];
    private readonly List<LegalHold> _holds = [];
    private readonly List<JournalRecord> _journal = [];

    public ComplianceLayerService()
    {
        _policies.Add(new RetentionPolicy("default-transactional", "Transactional mail", 365, true, "Default one year retention for transactional traffic."));
        _policies.Add(new RetentionPolicy("marketing-90", "Marketing mail", 90, true, "Short retention for campaign telemetry."));
        Audit("system", "compliance.initialized", "Default retention policies loaded.");
    }

    public AuditLogEntry Audit(string actor, string action, string details, string? tenant = null, string? messageId = null)
    {
        var entry = new AuditLogEntry(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, tenant ?? "default", actor, action, details, messageId);
        lock (_audit) _audit.Insert(0, entry);
        return entry;
    }

    public IReadOnlyList<AuditLogEntry> AuditLog(string? tenant = null, int take = 100)
    {
        lock (_audit)
            return _audit.Where(x => string.IsNullOrWhiteSpace(tenant) || string.Equals(x.Tenant, tenant, StringComparison.OrdinalIgnoreCase)).Take(take).ToList();
    }

    public RetentionPolicy UpsertPolicy(string id, string name, int days, bool lockEnabled, string description)
    {
        id = string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id.Trim();
        lock (_policies)
        {
            var existing = _policies.FirstOrDefault(x => x.Id == id);
            if (existing is not null) _policies.Remove(existing);
            var policy = new RetentionPolicy(id, name.Trim(), Math.Max(1, days), lockEnabled, description.Trim());
            _policies.Insert(0, policy);
            Audit("api", "retention.policy.upserted", $"Policy {policy.Name} = {policy.RetentionDays} days.");
            return policy;
        }
    }

    public IReadOnlyList<RetentionPolicy> Policies()
    {
        lock (_policies) return _policies.ToList();
    }

    public LegalHold CreateHold(string mailbox, string reason, string createdBy, DateTimeOffset? expiresUtc = null)
    {
        var hold = new LegalHold(Guid.NewGuid().ToString("N"), mailbox.Trim().ToLowerInvariant(), reason.Trim(), createdBy.Trim(), DateTimeOffset.UtcNow, expiresUtc, true);
        lock (_holds) _holds.Insert(0, hold);
        Audit(createdBy, "legalhold.created", reason, messageId: mailbox);
        return hold;
    }

    public IReadOnlyList<LegalHold> Holds()
    {
        lock (_holds) return _holds.ToList();
    }

    public JournalRecord Journal(string messageId, string from, string to, string subject, string rawHash)
    {
        var record = new JournalRecord(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, messageId, from, to, subject, rawHash);
        lock (_journal) _journal.Insert(0, record);
        Audit("system", "message.journaled", subject, messageId: messageId);
        return record;
    }

    public IReadOnlyList<JournalRecord> SearchJournal(string? query = null)
    {
        lock (_journal)
        {
            var items = _journal.AsEnumerable();
            if (!string.IsNullOrWhiteSpace(query))
                items = items.Where(x => x.From.Contains(query, StringComparison.OrdinalIgnoreCase) || x.To.Contains(query, StringComparison.OrdinalIgnoreCase) || x.Subject.Contains(query, StringComparison.OrdinalIgnoreCase));
            return items.Take(100).ToList();
        }
    }

    public GdprExportPackage ExportSubject(string email)
    {
        email = email.Trim().ToLowerInvariant();
        var journal = SearchJournal(email);
        var audit = AuditLog().Where(x => (x.MessageId ?? "").Contains(email, StringComparison.OrdinalIgnoreCase) || x.Details.Contains(email, StringComparison.OrdinalIgnoreCase)).ToList();
        Audit("api", "gdpr.export", $"Exported subject {email}.");
        return new GdprExportPackage(email, DateTimeOffset.UtcNow, audit, journal);
    }

    public GdprDeleteResult DeleteSubject(string email, bool dryRun = true)
    {
        email = email.Trim().ToLowerInvariant();
        var journalMatches = SearchJournal(email).Count;
        var protectedByHold = Holds().Any(x => x.Active && string.Equals(x.Mailbox, email, StringComparison.OrdinalIgnoreCase));
        Audit("api", dryRun ? "gdpr.delete.dryrun" : "gdpr.delete.requested", $"Subject={email}; matches={journalMatches}; protected={protectedByHold}");
        return new GdprDeleteResult(email, dryRun, protectedByHold, journalMatches, protectedByHold ? "Subject is under legal hold." : "Deletion request accepted for mutable stores.");
    }
}

public sealed class MailIntelligenceService
{
    private static readonly string[] SpamWords = ["free", "winner", "urgent", "casino", "bitcoin", "viagra", "limited offer", "100%", "click now", "деньги", "срочно", "выигрыш"];
    private static readonly string[] PhishingWords = ["verify your account", "password expires", "login immediately", "bank security", "подтвердите аккаунт", "пароль истекает"];

    public MessageIntelligenceReport Analyze(string? from, string? subject, string? body, string? rawHeaders = null)
    {
        var safeFrom = from ?? string.Empty;
        var safeSubject = subject ?? string.Empty;
        var safeBody = body ?? string.Empty;
        var text = string.Join(' ', safeSubject, safeBody, rawHeaders ?? "");
        var spamHits = SpamWords.Where(w => text.Contains(w, StringComparison.OrdinalIgnoreCase)).ToList();
        var phishingHits = PhishingWords.Where(w => text.Contains(w, StringComparison.OrdinalIgnoreCase)).ToList();
        var urlCount = Regex.Matches(text, @"https?://", RegexOptions.IgnoreCase).Count;
        var exclamations = text.Count(x => x == '!');
        var spamScore = Math.Clamp(spamHits.Count * 12 + Math.Min(urlCount, 8) * 4 + Math.Min(exclamations, 10), 0, 100);
        var phishingScore = Math.Clamp(phishingHits.Count * 25 + SuspiciousUrlBonus(text), 0, 100);
        var priority = DetectPriority(safeSubject, safeBody);
        var sentiment = DetectSentiment(safeBody);
        var intent = DetectIntent(safeSubject, safeBody);
        var tags = new List<string>();
        if (spamScore >= 55) tags.Add("spam-risk");
        if (phishingScore >= 45) tags.Add("phishing-risk");
        if (priority >= 70) tags.Add("priority");
        tags.Add(intent.ToLowerInvariant().Replace(' ', '-'));
        var summary = BuildSummary(safeBody);
        return new MessageIntelligenceReport(DateTimeOffset.UtcNow, safeFrom, safeSubject, spamScore, phishingScore, priority, sentiment, intent, tags.Distinct().ToList(), summary, spamHits.Concat(phishingHits).ToList());
    }

    private static int SuspiciousUrlBonus(string text) => Regex.IsMatch(text, @"https?://[^\s]*(bit\.ly|tinyurl|login|verify|secure|account)", RegexOptions.IgnoreCase) ? 25 : 0;
    private static int DetectPriority(string? subject, string? body) => Regex.IsMatch(subject + body, @"urgent|asap|critical|срочно|важно", RegexOptions.IgnoreCase) ? 85 : 40;
    private static string DetectSentiment(string? body) => Regex.IsMatch(body ?? "", @"thanks|great|excellent|спасибо|отлично", RegexOptions.IgnoreCase) ? "positive" : Regex.IsMatch(body ?? "", @"angry|bad|complaint|жалоба|плохо", RegexOptions.IgnoreCase) ? "negative" : "neutral";
    private static string DetectIntent(string? subject, string? body) => Regex.IsMatch(subject + body, @"invoice|payment|сч[её]т|оплат", RegexOptions.IgnoreCase) ? "Billing" : Regex.IsMatch(subject + body, @"meeting|calendar|встреч", RegexOptions.IgnoreCase) ? "Scheduling" : Regex.IsMatch(subject + body, @"unsubscribe|отпис", RegexOptions.IgnoreCase) ? "Unsubscribe" : "General";
    private static string BuildSummary(string? body)
    {
        body = Regex.Replace(body ?? "", "\\s+", " ").Trim();
        return body.Length <= 180 ? body : body[..180] + "…";
    }
}

public sealed class DlpEngineService
{
    private readonly List<DlpFinding> _findings = [];
    private static readonly (string Name, Regex Pattern, int Severity)[] Rules =
    [
        ("CreditCard", new Regex(@"\b(?:\d[ -]*?){13,19}\b", RegexOptions.Compiled), 80),
        ("IBAN", new Regex(@"\b[A-Z]{2}\d{2}[A-Z0-9]{11,30}\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), 75),
        ("ApiKey", new Regex(@"\b(?:sk|pk|ghp|xoxb|AKIA)[A-Za-z0-9_\-]{16,}\b", RegexOptions.Compiled), 90),
        ("PrivateKey", new Regex(@"-----BEGIN (?:RSA |EC |OPENSSH )?PRIVATE KEY-----", RegexOptions.Compiled), 100),
        ("PasswordLeak", new Regex(@"\b(password|passwd|pwd)\s*[:=]\s*\S{6,}", RegexOptions.Compiled | RegexOptions.IgnoreCase), 85)
    ];

    public DlpScanResult Scan(string content, string source = "api", string? messageId = null)
    {
        var found = new List<DlpFinding>();
        foreach (var rule in Rules)
        {
            foreach (Match match in rule.Pattern.Matches(content ?? string.Empty).Cast<Match>().Take(20))
            {
                var finding = new DlpFinding(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, source, messageId, rule.Name, Mask(match.Value), rule.Severity, BuildContext(content ?? string.Empty, match.Index));
                found.Add(finding);
            }
        }
        lock (_findings) _findings.InsertRange(0, found);
        var max = found.Count == 0 ? 0 : found.Max(x => x.Severity);
        return new DlpScanResult(DateTimeOffset.UtcNow, source, found.Count, max, found);
    }

    public IReadOnlyList<DlpFinding> Findings(int take = 100)
    {
        lock (_findings) return _findings.Take(take).ToList();
    }

    private static string Mask(string value) => value.Length <= 8 ? "********" : value[..4] + "…" + value[^4..];
    private static string BuildContext(string content, int index)
    {
        if (string.IsNullOrEmpty(content)) return string.Empty;
        var start = Math.Max(0, index - 32);
        var len = Math.Min(content.Length - start, 96);
        return Regex.Replace(content.Substring(start, len), "\\s+", " ");
    }
}

public sealed class ArchiveVaultService
{
    private readonly List<ArchiveVaultObject> _objects = [];
    private string _lastHash = "GENESIS";

    public ArchiveVaultObject Seal(string messageId, string mailbox, string subject, string rawContent, int retentionDays = 365)
    {
        var contentHash = Sha256(rawContent ?? string.Empty);
        var chainHash = Sha256(_lastHash + "|" + contentHash + "|" + messageId);
        var obj = new ArchiveVaultObject(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, messageId, mailbox, subject, contentHash, _lastHash, chainHash, DateTimeOffset.UtcNow.AddDays(Math.Max(1, retentionDays)), true);
        lock (_objects)
        {
            _objects.Insert(0, obj);
            _lastHash = chainHash;
        }
        return obj;
    }

    public ArchiveSearchResult Search(string? query = null)
    {
        lock (_objects)
        {
            var items = _objects.AsEnumerable();
            if (!string.IsNullOrWhiteSpace(query))
                items = items.Where(x => x.MessageId.Contains(query, StringComparison.OrdinalIgnoreCase) || x.Mailbox.Contains(query, StringComparison.OrdinalIgnoreCase) || x.Subject.Contains(query, StringComparison.OrdinalIgnoreCase));
            return new ArchiveSearchResult(DateTimeOffset.UtcNow, items.Take(100).ToList(), VerifyChainUnsafe());
        }
    }

    public VaultIntegrityReport Integrity()
    {
        lock (_objects) return new VaultIntegrityReport(DateTimeOffset.UtcNow, _objects.Count, VerifyChainUnsafe(), _lastHash);
    }

    private bool VerifyChainUnsafe()
    {
        var prev = "GENESIS";
        foreach (var obj in _objects.AsEnumerable().Reverse())
        {
            if (obj.PreviousHash != prev) return false;
            prev = obj.ChainHash;
        }
        return true;
    }

    private static string Sha256(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}

public sealed class SecurityCenterService
{
    private readonly List<SecurityEvent> _events = [];

    public SecurityEvent Record(string type, string severity, string actor, string details, string? tenant = null)
    {
        var ev = new SecurityEvent(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, tenant ?? "default", type, severity, actor, details);
        lock (_events) _events.Insert(0, ev);
        return ev;
    }

    public SecurityDashboard Dashboard(DlpEngineService dlp, ArchiveVaultService vault, ComplianceLayerService compliance)
    {
        lock (_events)
        {
            var threatScore = Math.Clamp(_events.Take(50).Sum(x => x.Severity switch { "critical" => 12, "high" => 8, "medium" => 4, _ => 1 }), 0, 100);
            return new SecurityDashboard(DateTimeOffset.UtcNow, threatScore, _events.Take(20).ToList(), dlp.Findings(20), vault.Integrity(), compliance.AuditLog(take: 20));
        }
    }

    public IReadOnlyList<SecurityEvent> Events(int take = 100)
    {
        lock (_events) return _events.Take(take).ToList();
    }
}

public sealed class AbusePreventionService
{
    private readonly List<AbuseSignal> _signals = [];

    public AbuseSignal AnalyzeSendingPattern(string tenant, string ip, string domain, int messagesLastMinute, int uniqueRecipients, int failures)
    {
        var score = Math.Clamp(messagesLastMinute / 10 + uniqueRecipients / 20 + failures * 4 + (IsSnowshoe(ip, domain) ? 20 : 0), 0, 100);
        var kind = score >= 75 ? "spam-burst" : score >= 50 ? "suspicious-sending" : "normal";
        var signal = new AbuseSignal(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, tenant, ip, domain, kind, score, messagesLastMinute, uniqueRecipients, failures);
        lock (_signals) _signals.Insert(0, signal);
        return signal;
    }

    public IReadOnlyList<AbuseSignal> Signals(int take = 100)
    {
        lock (_signals) return _signals.Take(take).ToList();
    }

    private static bool IsSnowshoe(string ip, string domain) => !string.IsNullOrWhiteSpace(ip) && !string.IsNullOrWhiteSpace(domain) && ip.Split('.').Length == 4 && domain.Split('.').Length >= 2;
}

public sealed record AuditLogEntry(string Id, DateTimeOffset Utc, string Tenant, string Actor, string Action, string Details, string? MessageId);
public sealed record RetentionPolicy(string Id, string Name, int RetentionDays, bool RetentionLockEnabled, string Description);
public sealed record LegalHold(string Id, string Mailbox, string Reason, string CreatedBy, DateTimeOffset CreatedUtc, DateTimeOffset? ExpiresUtc, bool Active);
public sealed record JournalRecord(string Id, DateTimeOffset Utc, string MessageId, string From, string To, string Subject, string RawHash);
public sealed record GdprExportPackage(string Subject, DateTimeOffset ExportedUtc, IReadOnlyList<AuditLogEntry> Audit, IReadOnlyList<JournalRecord> Journal);
public sealed record GdprDeleteResult(string Subject, bool DryRun, bool ProtectedByLegalHold, int MatchingRecords, string Status);
public sealed record MessageIntelligenceReport(DateTimeOffset Utc, string From, string Subject, int SpamProbability, int PhishingProbability, int PriorityScore, string Sentiment, string Intent, IReadOnlyList<string> Tags, string Summary, IReadOnlyList<string> Evidence);
public sealed record DlpFinding(string Id, DateTimeOffset Utc, string Source, string? MessageId, string Rule, string MaskedValue, int Severity, string Context);
public sealed record DlpScanResult(DateTimeOffset Utc, string Source, int Count, int MaxSeverity, IReadOnlyList<DlpFinding> Findings);
public sealed record ArchiveVaultObject(string Id, DateTimeOffset SealedUtc, string MessageId, string Mailbox, string Subject, string ContentHash, string PreviousHash, string ChainHash, DateTimeOffset RetentionUntilUtc, bool WormLocked);
public sealed record ArchiveSearchResult(DateTimeOffset Utc, IReadOnlyList<ArchiveVaultObject> Objects, bool ChainValid);
public sealed record VaultIntegrityReport(DateTimeOffset Utc, int ObjectCount, bool ChainValid, string HeadHash);
public sealed record SecurityEvent(string Id, DateTimeOffset Utc, string Tenant, string Type, string Severity, string Actor, string Details);
public sealed record SecurityDashboard(DateTimeOffset Utc, int ThreatScore, IReadOnlyList<SecurityEvent> Events, IReadOnlyList<DlpFinding> DlpFindings, VaultIntegrityReport Vault, IReadOnlyList<AuditLogEntry> Audit);
public sealed record AbuseSignal(string Id, DateTimeOffset Utc, string Tenant, string Ip, string Domain, string Kind, int Score, int MessagesLastMinute, int UniqueRecipients, int Failures);
