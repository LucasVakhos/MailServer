using System.Collections.Concurrent;

namespace GH.MailServer.Web.Services;

public class SenderReputationService
{
    private readonly ConcurrentDictionary<string, int> _score = new();

    public int GetScore(string sender)
    {
        return _score.TryGetValue(sender, out var s) ? s : 50;
    }

    public void Increase(string sender, int delta = 5)
    {
        _score.AddOrUpdate(sender, 50 + delta, (_, old) => Math.Min(100, old + delta));
    }

    public void Decrease(string sender, int delta = 10)
    {
        _score.AddOrUpdate(sender, 50 - delta, (_, old) => Math.Max(0, old - delta));
    }

    public bool IsTrusted(string sender) => GetScore(sender) > 70;
}
