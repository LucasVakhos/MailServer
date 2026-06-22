using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace GH.MailServer.Web.Services;

public sealed class BayesianSpamClassifierService(IOptions<WebMailOptions> options)
{
    private readonly WebMailOptions _options = options.Value;
    private readonly object _sync = new();

    public SpamScoreResult Evaluate(string from, string subject, string body)
    {
        var model = LoadModel();
        var tokens = Tokenize(subject + " " + body).Distinct(StringComparer.OrdinalIgnoreCase).Take(80).ToList();
        double spam = 0.5;
        var reasons = new List<string>();

        foreach (var token in tokens)
        {
            model.SpamTokens.TryGetValue(token, out var s);
            model.HamTokens.TryGetValue(token, out var h);
            if (s == 0 && h == 0) continue;

            var p = (s + 1.0) / (s + h + 2.0);
            spam = Combine(spam, p);
            if (p >= 0.75) reasons.Add($"spam-token:{token}");
        }

        var heuristic = HeuristicScore(from, subject, body, reasons);
        var bayes = (int)Math.Round(spam * 100);
        var score = Math.Clamp((bayes + heuristic) / 2, 0, 100);
        return new SpamScoreResult(score, score >= _options.SpamThreshold, reasons.Take(12).ToList());
    }

    public void Learn(string subject, string body, bool isSpam)
    {
        lock (_sync)
        {
            var model = LoadModel();
            var target = isSpam ? model.SpamTokens : model.HamTokens;
            foreach (var token in Tokenize(subject + " " + body))
                target[token] = target.TryGetValue(token, out var count) ? count + 1 : 1;

            if (isSpam) model.SpamSamples++; else model.HamSamples++;
            SaveModel(model);
        }
    }

    public SpamTrainingStats GetStats()
    {
        var model = LoadModel();
        return new SpamTrainingStats(model.SpamSamples, model.HamSamples, model.SpamTokens.Count, model.HamTokens.Count, _options.SpamThreshold);
    }

    private int HeuristicScore(string from, string subject, string body, List<string> reasons)
    {
        var score = 0;
        var text = (subject + " " + body).ToLowerInvariant();
        if (text.Contains("free") || text.Contains("winner") || text.Contains("viagra") || text.Contains("crypto")) { score += 25; reasons.Add("suspicious-keyword"); }
        if (Regex.Matches(body ?? "", "https?://", RegexOptions.IgnoreCase).Count >= 5) { score += 20; reasons.Add("many-links"); }
        if (!from.Contains('@')) { score += 10; reasons.Add("bad-from"); }
        if (string.IsNullOrWhiteSpace(subject)) { score += 10; reasons.Add("empty-subject"); }
        return Math.Clamp(score, 0, 100);
    }

    private static double Combine(double current, double next)
    {
        var a = current * next;
        var b = (1 - current) * (1 - next);
        return b <= 0 ? 0.99 : a / (a + b);
    }

    private static IEnumerable<string> Tokenize(string text)
    {
        foreach (Match m in Regex.Matches(text ?? "", @"[\p{L}\p{N}]{3,32}"))
            yield return m.Value.ToLowerInvariant();
    }

    private SpamModel LoadModel()
    {
        var path = ModelPath();
        if (!File.Exists(path)) return new SpamModel();
        try { return JsonSerializer.Deserialize<SpamModel>(File.ReadAllText(path), JsonOptions.Default) ?? new SpamModel(); }
        catch { return new SpamModel(); }
    }

    private void SaveModel(SpamModel model)
    {
        var path = ModelPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(model, JsonOptions.Default));
    }

    private string ModelPath() => Path.Combine(Path.GetFullPath(_options.SpamPath), "bayes-model.json");
}

public sealed record SpamScoreResult(int Score, bool IsSpam, IReadOnlyList<string> Reasons);
public sealed record SpamTrainingStats(int SpamSamples, int HamSamples, int SpamTokens, int HamTokens, int Threshold);
public sealed class SpamModel
{
    public int SpamSamples { get; set; }
    public int HamSamples { get; set; }
    public Dictionary<string, int> SpamTokens { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> HamTokens { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
