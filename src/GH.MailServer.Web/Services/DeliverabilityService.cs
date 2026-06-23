using System.Net;
using System.Text.RegularExpressions;

namespace GH.MailServer.Web.Services;

public sealed class DeliverabilityService(SenderReputationService reputation, BayesianSpamClassifierService spam)
{
    public DeliverabilityReport Inspect(string from, string subject, string body, string rawHeaders = "")
    {
        var sender = NormalizeEmail(from);
        var domain = ExtractDomain(sender);
        var headerText = rawHeaders ?? string.Empty;
        var authHeader = ExtractAuthenticationResults(headerText);

        var spf = EvaluateAuthToken(authHeader, "spf", headerText);
        var dkim = EvaluateAuthToken(authHeader, "dkim", headerText);
        var dmarc = EvaluateAuthToken(authHeader, "dmarc", headerText);
        var spamScore = spam.Evaluate(sender, subject, body);
        var reputationScore = reputation.GetScore(sender);

        var score = 100;
        var recommendations = new List<string>();

        ApplyPenalty(spf, 20, 8, "SPF не подтверждён. Проверьте TXT SPF-запись домена отправителя.");
        ApplyPenalty(dkim, 20, 8, "DKIM не подтверждён. Проверьте подпись и selector._domainkey.");
        ApplyPenalty(dmarc, 15, 6, "DMARC не подтверждён. Добавьте _dmarc TXT policy для домена.");

        if (spamScore.Score >= 70)
        {
            score -= 30;
            recommendations.Add("Письмо похоже на спам: уменьшите количество ссылок, подозрительные слова и HTML-шум.");
        }
        else if (spamScore.Score >= 45)
        {
            score -= 12;
            recommendations.Add("Спам-риск средний: проверьте тему, ссылки и тело письма.");
        }

        if (reputationScore < 30)
        {
            score -= 25;
            recommendations.Add("Низкая репутация отправителя. Нужна прогревочная отправка и меньше жалоб.");
        }
        else if (reputationScore < 50)
        {
            score -= 10;
            recommendations.Add("Репутация отправителя слабая. Следите за bounce/spam-report.");
        }

        if (string.IsNullOrWhiteSpace(domain))
        {
            score -= 10;
            recommendations.Add("Адрес отправителя некорректен: нет домена.");
        }

        score = Math.Clamp(score, 0, 100);
        var status = score >= 80 ? "excellent" : score >= 60 ? "ok" : score >= 40 ? "risky" : "bad";
        if (recommendations.Count == 0) recommendations.Add("Выглядит хорошо: базовые проверки пройдены.");

        return new DeliverabilityReport(
            DateTimeOffset.UtcNow,
            sender,
            domain,
            status,
            score,
            spf,
            dkim,
            dmarc,
            spamScore.Score,
            spamScore.IsSpam,
            spamScore.Reasons,
            reputationScore,
            recommendations.Distinct(StringComparer.OrdinalIgnoreCase).ToList());

        void ApplyPenalty(AuthCheckResult check, int failPenalty, int unknownPenalty, string recommendation)
        {
            if (check.Status == AuthStatus.Fail)
            {
                score -= failPenalty;
                recommendations.Add(recommendation);
            }
            else if (check.Status == AuthStatus.Unknown)
            {
                score -= unknownPenalty;
                recommendations.Add(recommendation);
            }
        }
    }

    public DomainDnsHints BuildDnsHints(string domain, string selector = "mail")
    {
        domain = (domain ?? string.Empty).Trim().Trim('@').ToLowerInvariant();
        return new DomainDnsHints(
            domain,
            domain.Length == 0 ? "" : $"v=spf1 mx a ip4:{GuessLocalIp()} ~all",
            domain.Length == 0 ? "" : $"{selector}._domainkey.{domain}",
            "v=DKIM1; k=rsa; p=PASTE_PUBLIC_KEY_HERE",
            domain.Length == 0 ? "" : $"_dmarc.{domain}",
            "v=DMARC1; p=quarantine; rua=mailto:dmarc@" + domain + "; adkim=s; aspf=s");
    }

    private static AuthCheckResult EvaluateAuthToken(string authHeader, string token, string rawHeaders)
    {
        var source = string.IsNullOrWhiteSpace(authHeader) ? rawHeaders : authHeader;
        if (string.IsNullOrWhiteSpace(source))
            return new AuthCheckResult(token.ToUpperInvariant(), AuthStatus.Unknown, "no-authentication-results", "Authentication-Results заголовок не найден.");

        var match = Regex.Match(source, $@"\b{Regex.Escape(token)}\s*=\s*(pass|fail|softfail|neutral|none|temperror|permerror)", RegexOptions.IgnoreCase);
        if (!match.Success)
            return new AuthCheckResult(token.ToUpperInvariant(), AuthStatus.Unknown, "not-found", $"Результат {token.ToUpperInvariant()} не найден в заголовках.");

        var value = match.Groups[1].Value.ToLowerInvariant();
        return value switch
        {
            "pass" => new AuthCheckResult(token.ToUpperInvariant(), AuthStatus.Pass, value, "Проверка пройдена."),
            "fail" or "softfail" or "permerror" => new AuthCheckResult(token.ToUpperInvariant(), AuthStatus.Fail, value, "Проверка не пройдена."),
            _ => new AuthCheckResult(token.ToUpperInvariant(), AuthStatus.Unknown, value, "Результат нейтральный или временно неизвестен.")
        };
    }

    private static string ExtractAuthenticationResults(string rawHeaders)
    {
        var lines = (rawHeaders ?? string.Empty).Replace("\r\n", "\n").Split('\n');
        var result = new List<string>();
        var collecting = false;
        foreach (var line in lines)
        {
            if (line.StartsWith("Authentication-Results:", StringComparison.OrdinalIgnoreCase))
            {
                collecting = true;
                result.Add(line);
                continue;
            }

            if (collecting && (line.StartsWith(' ') || line.StartsWith('\t')))
            {
                result.Add(line.Trim());
                continue;
            }

            if (collecting) break;
        }
        return string.Join(' ', result);
    }

    private static string NormalizeEmail(string value)
    {
        value = (value ?? string.Empty).Trim();
        var match = Regex.Match(value, @"[A-Z0-9._%+\-]+@[A-Z0-9.\-]+\.[A-Z]{2,}", RegexOptions.IgnoreCase);
        return match.Success ? match.Value.ToLowerInvariant() : value.ToLowerInvariant();
    }

    private static string ExtractDomain(string? email)
    {
        var normalized = email ?? string.Empty;
        var at = normalized.LastIndexOf('@');
        return at >= 0 && at + 1 < normalized.Length ? normalized[(at + 1)..].ToLowerInvariant() : string.Empty;
    }

    private static string GuessLocalIp()
    {
        try
        {
            return Dns.GetHostAddresses(Dns.GetHostName()).FirstOrDefault(x => x.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)?.ToString() ?? "127.0.0.1";
        }
        catch { return "127.0.0.1"; }
    }
}

public enum AuthStatus { Pass, Fail, Unknown }
public sealed record AuthCheckResult(string Name, AuthStatus Status, string RawValue, string Details);
public sealed record DeliverabilityReport(DateTimeOffset Utc, string Sender, string Domain, string Status, int Score, AuthCheckResult Spf, AuthCheckResult Dkim, AuthCheckResult Dmarc, int SpamScore, bool IsSpam, IReadOnlyList<string> SpamReasons, int ReputationScore, IReadOnlyList<string> Recommendations);
public sealed record DomainDnsHints(string Domain, string SpfTxt, string DkimHost, string DkimTxt, string DmarcHost, string DmarcTxt);
