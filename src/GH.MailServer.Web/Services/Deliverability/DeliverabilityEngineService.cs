using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace GH.MailServer.Web.Services.Deliverability;

public sealed class DeliverabilityEngineService(SenderReputationService reputation)
{
    private readonly ConcurrentDictionary<string, WarmupPlan> _warmups = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SuppressionEntry> _suppression = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, FeedbackLoopEvent> _fbl = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<DeliverabilityAuditEvent> _audit = new();

    public async Task<AuthenticationReport> AuthenticateAsync(string mailFrom, string heloDomain, string remoteIp, string rawHeaders, string body, CancellationToken ct = default)
    {
        var domain = ExtractDomain(mailFrom);
        var ip = IPAddress.TryParse(remoteIp, out var parsed) ? parsed : IPAddress.Loopback;
        var spf = await EvaluateSpfAsync(domain, heloDomain, ip, ct);
        var dkim = VerifyDkim(rawHeaders, body);
        var dmarc = EvaluateDmarc(domain, spf, dkim, rawHeaders);
        var score = CalculateReputation(mailFrom, domain, spf, dkim, dmarc);
        Audit("auth.checked", domain, $"SPF={spf.Result}; DKIM={dkim.Result}; DMARC={dmarc.PolicyResult}; Score={score.Score}");
        return new AuthenticationReport(DateTimeOffset.UtcNow, mailFrom, domain, remoteIp, spf, dkim, dmarc, score);
    }

    public async Task<SpfCheckResult> EvaluateSpfAsync(string domain, string heloDomain, IPAddress ip, CancellationToken ct = default)
    {
        domain = NormalizeDomain(domain);
        if (string.IsNullOrWhiteSpace(domain)) return new("SPF", SpfResult.None, domain, "empty-domain", []);
        var txt = await ResolveTxtAsync(domain, ct);
        var record = txt.FirstOrDefault(x => x.StartsWith("v=spf1", StringComparison.OrdinalIgnoreCase));
        if (record is null) return new("SPF", SpfResult.None, domain, "no-spf-record", []);
        var mechanisms = record.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Skip(1).ToList();
        foreach (var mech in mechanisms)
        {
            var qualifier = mech[0] is '+' or '-' or '~' or '?' ? mech[0] : '+';
            var token = qualifier == '+' ? mech : mech[1..];
            if (token.Equals("all", StringComparison.OrdinalIgnoreCase)) return SpfMatched(domain, record, qualifier, token);
            if (token.StartsWith("ip4:", StringComparison.OrdinalIgnoreCase) && ip.AddressFamily == AddressFamily.InterNetwork && MatchIp4(ip, token[4..])) return SpfMatched(domain, record, qualifier, token);
            if (token.StartsWith("ip6:", StringComparison.OrdinalIgnoreCase) && ip.AddressFamily == AddressFamily.InterNetworkV6 && MatchIp6(ip, token[4..])) return SpfMatched(domain, record, qualifier, token);
            if (token.Equals("a", StringComparison.OrdinalIgnoreCase) && await HostHasAddressAsync(domain, ip, ct)) return SpfMatched(domain, record, qualifier, token);
            if (token.StartsWith("include:", StringComparison.OrdinalIgnoreCase))
            {
                var nested = await EvaluateSpfAsync(token[8..], heloDomain, ip, ct);
                if (nested.Result == SpfResult.Pass) return SpfMatched(domain, record, qualifier, token);
            }
        }
        return new("SPF", SpfResult.Neutral, domain, record, mechanisms);
    }

    public DkimSignResult SignDkim(string domain, string selector, string privateKeyPem, string headers, string body)
    {
        using var rsa = RSA.Create();
        rsa.ImportFromPem(privateKeyPem);
        var bodyHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeBody(body))));
        var dkimBase = $"v=1; a=rsa-sha256; c=relaxed/relaxed; d={NormalizeDomain(domain)}; s={selector}; bh={bodyHash}; h=from:to:subject:date; b=";
        var signature = Convert.ToBase64String(rsa.SignData(Encoding.UTF8.GetBytes(RelaxedHeaders(headers) + dkimBase), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        return new DkimSignResult("DKIM-Signature: " + dkimBase + signature, selector, domain, bodyHash);
    }

    public DkimCheckResult VerifyDkim(string rawHeaders, string body)
    {
        if (string.IsNullOrWhiteSpace(rawHeaders) || !rawHeaders.Contains("DKIM-Signature:", StringComparison.OrdinalIgnoreCase))
            return new("DKIM", DkimResult.None, "", "", "DKIM-Signature header not found.");
        var d = Regex.Match(rawHeaders, @"\bd\s*=\s*([^;\s]+)", RegexOptions.IgnoreCase).Groups[1].Value;
        var s = Regex.Match(rawHeaders, @"\bs\s*=\s*([^;\s]+)", RegexOptions.IgnoreCase).Groups[1].Value;
        var bh = Regex.Match(rawHeaders, @"\bbh\s*=\s*([^;\s]+)", RegexOptions.IgnoreCase).Groups[1].Value;
        var expected = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeBody(body))));
        var ok = !string.IsNullOrWhiteSpace(bh) && string.Equals(bh, expected, StringComparison.Ordinal);
        return new("DKIM", ok ? DkimResult.Pass : DkimResult.Fail, d, s, ok ? "Body hash matches." : "Body hash mismatch or unsupported signature.");
    }

    public DmarcEvaluation EvaluateDmarc(string fromDomain, SpfCheckResult spf, DkimCheckResult dkim, string rawHeaders)
    {
        var alignedSpf = spf.Result == SpfResult.Pass && SameOrgDomain(fromDomain, spf.Domain);
        var alignedDkim = dkim.Result == DkimResult.Pass && SameOrgDomain(fromDomain, dkim.Domain);
        var policy = ReadDmarcPolicy(rawHeaders);
        var pass = alignedSpf || alignedDkim;
        var result = pass ? DmarcPolicyResult.Pass : policy.Policy switch
        {
            "reject" => DmarcPolicyResult.Reject,
            "quarantine" => DmarcPolicyResult.Quarantine,
            _ => DmarcPolicyResult.None
        };
        return new(fromDomain, policy.Policy, policy.Rua, policy.Ruf, alignedSpf, alignedDkim, result);
    }

    public ReputationSnapshot CalculateReputation(string sender, string domain, SpfCheckResult spf, DkimCheckResult dkim, DmarcEvaluation dmarc)
    {
        var baseScore = reputation.GetScore(sender);
        var domainScore = Math.Clamp(baseScore + AuthBonus(spf, dkim, dmarc), 0, 100);
        var tenantScore = Math.Clamp(domainScore - _suppression.Values.Count(x => x.Domain.Equals(domain, StringComparison.OrdinalIgnoreCase)) * 2, 0, 100);
        var ipScore = Math.Clamp(domainScore - _fbl.Values.Count(x => x.Domain.Equals(domain, StringComparison.OrdinalIgnoreCase)) * 3, 0, 100);
        return new(domainScore, ipScore, tenantScore, Math.Clamp((domainScore + ipScore + tenantScore) / 3, 0, 100), DateTimeOffset.UtcNow);
    }

    public BounceClassification ClassifyBounce(string? smtpCode, string? enhancedCode, string? text)
    {
        var safeSmtpCode = smtpCode ?? string.Empty;
        var safeEnhancedCode = enhancedCode ?? string.Empty;
        var safeText = text ?? string.Empty;
        var code = int.TryParse(safeSmtpCode, out var c) ? c : 0;
        var lower = safeText.ToLowerInvariant();
        BounceKind kind = code switch
        {
            550 or 551 or 553 => BounceKind.HardBounce,
            552 when lower.Contains("full") || lower.Contains("quota") => BounceKind.MailboxFull,
            421 or 450 or 451 or 452 => BounceKind.Transient,
            554 when lower.Contains("spam") => BounceKind.SpamBounce,
            554 => BounceKind.PolicyBounce,
            _ when lower.Contains("greylist") => BounceKind.Greylisted,
            _ => BounceKind.SoftBounce
        };
        var suppress = kind is BounceKind.HardBounce or BounceKind.SpamBounce or BounceKind.PolicyBounce;
        var retry = kind is BounceKind.Transient or BounceKind.Greylisted or BounceKind.MailboxFull;
        return new(kind, safeSmtpCode, safeEnhancedCode, safeText, suppress, retry, RecommendRetry(code, kind));
    }

    public RetryDecision DecideRetry(string smtpCode, int attempt, string domain)
    {
        var code = int.TryParse(smtpCode, out var c) ? c : 0;
        var classification = ClassifyBounce(smtpCode, "", "");
        if (attempt >= 8 || classification.Suppress) return new(false, true, TimeSpan.Zero, "suppress-or-deadletter");
        var delay = code switch
        {
            421 => TimeSpan.FromMinutes(10 * Math.Max(1, attempt)),
            450 or 451 => TimeSpan.FromMinutes(15 * Math.Max(1, attempt)),
            452 => TimeSpan.FromMinutes(30 * Math.Max(1, attempt)),
            _ => TimeSpan.FromMinutes(5 * Math.Max(1, attempt))
        };
        return new(classification.Retry, false, delay, classification.Kind.ToString());
    }

    public ThrottleDecision DecideThrottle(string tenantId, string domain, ReputationSnapshot reputationScore, int recentBounces, int recentComplaints)
    {
        var concurrency = reputationScore.Score switch { >= 80 => 12, >= 60 => 6, >= 40 => 3, _ => 1 };
        var perMinute = reputationScore.Score switch { >= 80 => 600, >= 60 => 240, >= 40 => 60, _ => 15 };
        if (recentBounces > 10) perMinute /= 2;
        if (recentComplaints > 0) { perMinute = Math.Min(perMinute, 30); concurrency = Math.Min(concurrency, 2); }
        return new(tenantId, domain, Math.Max(1, concurrency), Math.Max(1, perMinute), recentComplaints > 0 || reputationScore.Score < 40, reputationScore.Score < 50 ? "slow-lane" : "normal");
    }

    public WarmupPlan StartWarmup(string domain, string ipPool = "default")
    {
        var plan = new WarmupPlan(domain, ipPool, DateOnly.FromDateTime(DateTime.UtcNow), [50, 100, 250, 500, 1000, 1500, 2500, 4000, 6000, 9000]);
        _warmups[domain] = plan; Audit("warmup.started", domain, $"Pool={ipPool}"); return plan;
    }

    public IReadOnlyList<WarmupDay> GetWarmupSchedule(string domain)
    {
        if (!_warmups.TryGetValue(domain, out var plan)) plan = StartWarmup(domain);
        return plan.DailyLimits.Select((limit, i) => new WarmupDay(plan.StartDate.AddDays(i), limit, i + 1 <= (DateTime.UtcNow.Date - plan.StartDate.ToDateTime(TimeOnly.MinValue)).Days + 1)).ToList();
    }

    public SuppressionEntry Suppress(string email, SuppressionReason reason, string source)
    {
        var entry = new SuppressionEntry(email.ToLowerInvariant(), ExtractDomain(email), reason, source, DateTimeOffset.UtcNow);
        _suppression[entry.Email] = entry; Audit("suppression.added", entry.Domain, $"{entry.Email} => {reason}"); return entry;
    }

    public IReadOnlyList<SuppressionEntry> Suppressions(string? domain = null) => _suppression.Values.Where(x => string.IsNullOrWhiteSpace(domain) || x.Domain.Equals(domain, StringComparison.OrdinalIgnoreCase)).OrderByDescending(x => x.Utc).ToList();

    public FeedbackLoopEvent IngestFeedbackLoop(string provider, string recipient, string complaintType, string messageId)
    {
        var item = new FeedbackLoopEvent(Guid.NewGuid().ToString("N"), provider, recipient, ExtractDomain(recipient), complaintType, messageId, DateTimeOffset.UtcNow);
        _fbl[item.Id] = item; Suppress(recipient, SuppressionReason.Complained, provider); Audit("fbl.complaint", item.Domain, $"{provider}: {recipient}"); return item;
    }

    public DeliverabilityDashboard Dashboard()
    {
        var suppress = _suppression.Values.ToList();
        var fbl = _fbl.Values.ToList();
        return new DeliverabilityDashboard(
            DateTimeOffset.UtcNow,
            _warmups.Values.ToList(),
            suppress.GroupBy(x => x.Reason).ToDictionary(x => x.Key.ToString(), x => x.Count()),
            fbl.GroupBy(x => x.Provider).ToDictionary(x => x.Key, x => x.Count()),
            _audit.Reverse().Take(50).ToList());
    }

    private static int AuthBonus(SpfCheckResult spf, DkimCheckResult dkim, DmarcEvaluation dmarc) =>
        (spf.Result == SpfResult.Pass ? 8 : -8) + (dkim.Result == DkimResult.Pass ? 8 : -8) + (dmarc.PolicyResult == DmarcPolicyResult.Pass ? 10 : -10);

    private void Audit(string type, string domain, string details)
    {
        _audit.Enqueue(new DeliverabilityAuditEvent(DateTimeOffset.UtcNow, type, domain, details));
        while (_audit.Count > 500 && _audit.TryDequeue(out _)) { }
    }

    private static SpfCheckResult SpfMatched(string domain, string record, char qualifier, string token) => new("SPF", qualifier switch { '-' => SpfResult.Fail, '~' => SpfResult.SoftFail, '?' => SpfResult.Neutral, _ => SpfResult.Pass }, domain, record, [token]);
    private static bool MatchIp4(IPAddress ip, string cidr) => MatchCidr(ip, cidr);
    private static bool MatchIp6(IPAddress ip, string cidr) => MatchCidr(ip, cidr);
    private static bool MatchCidr(IPAddress ip, string cidr) { var host = cidr.Split('/')[0]; return IPAddress.TryParse(host, out var expected) && expected.Equals(ip); }
    private static async Task<bool> HostHasAddressAsync(string host, IPAddress ip, CancellationToken ct) { try { var addresses = await Dns.GetHostAddressesAsync(host, ct); return addresses.Any(x => x.Equals(ip)); } catch { return false; } }
    private static Task<IReadOnlyList<string>> ResolveTxtAsync(string domain, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]); // hook for real DNS TXT resolver
    private static string NormalizeBody(string body) => Regex.Replace((body ?? string.Empty).Replace("\r\n", "\n"), "\n+$", "\n");
    private static string RelaxedHeaders(string headers) => string.Join('\n', (headers ?? string.Empty).Replace("\r\n", "\n").Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0));
    private static string NormalizeDomain(string value) => (value ?? string.Empty).Trim().Trim('.').ToLowerInvariant();
    private static string ExtractDomain(string? email)
    {
        var safeEmail = email ?? string.Empty;
        var m = Regex.Match(safeEmail, @"@([A-Z0-9.-]+)", RegexOptions.IgnoreCase);
        return NormalizeDomain(m.Success ? m.Groups[1].Value : safeEmail);
    }
    private static bool SameOrgDomain(string? a, string? b)
    {
        var left = NormalizeDomain(a ?? string.Empty);
        var right = NormalizeDomain(b ?? string.Empty);
        return left.Length > 0 && right.Length > 0 &&
            (left.EndsWith(right, StringComparison.OrdinalIgnoreCase) || right.EndsWith(left, StringComparison.OrdinalIgnoreCase));
    }
    private static (string Policy, string Rua, string Ruf) ReadDmarcPolicy(string rawHeaders)
    {
        var ar = rawHeaders ?? string.Empty;
        var p = Regex.Match(ar, @"dmarc=(pass|fail|none|quarantine|reject)", RegexOptions.IgnoreCase).Groups[1].Value.ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(p)) p = "quarantine";
        return (p == "pass" ? "none" : p, Regex.Match(ar, @"rua=([^;\s]+)", RegexOptions.IgnoreCase).Groups[1].Value, Regex.Match(ar, @"ruf=([^;\s]+)", RegexOptions.IgnoreCase).Groups[1].Value);
    }
    private static TimeSpan RecommendRetry(int code, BounceKind kind) => kind switch { BounceKind.Transient => TimeSpan.FromMinutes(code == 421 ? 10 : 15), BounceKind.Greylisted => TimeSpan.FromMinutes(30), BounceKind.MailboxFull => TimeSpan.FromHours(4), _ => TimeSpan.Zero };
}

public enum SpfResult { None, Pass, Fail, SoftFail, Neutral, TempError, PermError }
public enum DkimResult { None, Pass, Fail, TempError, PermError }
public enum DmarcPolicyResult { Pass, None, Quarantine, Reject }
public enum BounceKind { HardBounce, SoftBounce, Transient, BlockBounce, SpamBounce, PolicyBounce, MailboxFull, Greylisted }
public enum SuppressionReason { Bounced, Complained, Unsubscribed, Invalid, ManualBlocked }

public sealed record SpfCheckResult(string Name, SpfResult Result, string Domain, string Record, IReadOnlyList<string> MatchedMechanisms);
public sealed record DkimCheckResult(string Name, DkimResult Result, string Domain, string Selector, string Details);
public sealed record DkimSignResult(string Header, string Selector, string Domain, string BodyHash);
public sealed record DmarcEvaluation(string Domain, string Policy, string Rua, string Ruf, bool SpfAligned, bool DkimAligned, DmarcPolicyResult PolicyResult);
public sealed record ReputationSnapshot(int DomainScore, int IpScore, int TenantScore, int Score, DateTimeOffset Utc);
public sealed record AuthenticationReport(DateTimeOffset Utc, string MailFrom, string Domain, string RemoteIp, SpfCheckResult Spf, DkimCheckResult Dkim, DmarcEvaluation Dmarc, ReputationSnapshot Reputation);
public sealed record BounceClassification(BounceKind Kind, string SmtpCode, string EnhancedCode, string Text, bool Suppress, bool Retry, TimeSpan RetryAfter);
public sealed record RetryDecision(bool Retry, bool DeadLetter, TimeSpan Delay, string Reason);
public sealed record ThrottleDecision(string TenantId, string Domain, int MaxConcurrency, int MaxPerMinute, bool Reroute, string Lane);
public sealed record WarmupPlan(string Domain, string IpPool, DateOnly StartDate, IReadOnlyList<int> DailyLimits);
public sealed record WarmupDay(DateOnly Date, int Limit, bool Active);
public sealed record SuppressionEntry(string Email, string Domain, SuppressionReason Reason, string Source, DateTimeOffset Utc);
public sealed record FeedbackLoopEvent(string Id, string Provider, string Recipient, string Domain, string ComplaintType, string MessageId, DateTimeOffset Utc);
public sealed record DeliverabilityAuditEvent(DateTimeOffset Utc, string Type, string Domain, string Details);
public sealed record DeliverabilityDashboard(DateTimeOffset Utc, IReadOnlyList<WarmupPlan> Warmups, IReadOnlyDictionary<string, int> SuppressionByReason, IReadOnlyDictionary<string, int> ComplaintsByProvider, IReadOnlyList<DeliverabilityAuditEvent> Audit);
