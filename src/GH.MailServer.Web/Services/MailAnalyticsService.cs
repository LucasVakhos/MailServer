using Microsoft.Extensions.Options;

namespace GH.MailServer.Web.Services;

public sealed class MailAnalyticsService(IOptions<WebMailOptions> options, QueueDashboardService queue, SenderReputationService reputation, BayesianSpamClassifierService spam)
{
    private readonly WebMailOptions _options = options.Value;
    private readonly SenderReputationService _reputation = reputation;

    public AnalyticsSnapshot Snapshot()
    {
        var counters = queue.Counters();
        var training = spam.GetStats();
        var sampleReputation = _reputation.GetScore("postmaster@" + _options.DefaultDomain);
        return new AnalyticsSnapshot(
            DateTimeOffset.UtcNow,
            counters.Pending,
            counters.Processing,
            counters.Sent,
            counters.Failed,
            counters.Bounced,
            training.SpamSamples,
            training.HamSamples,
            _options.ClusterEnabled,
            _options.NodeName,
            sampleReputation);
    }

    public IReadOnlyList<AnalyticsMetric> Metrics()
    {
        var s = Snapshot();
        return
        [
            new("Queue pending", s.QueuePending.ToString()),
            new("Queue processing", s.QueueProcessing.ToString()),
            new("Queue sent", s.QueueSent.ToString()),
            new("Queue failed", s.QueueFailed.ToString()),
            new("Spam samples", s.SpamSamples.ToString()),
            new("Ham samples", s.HamSamples.ToString()),
            new("Postmaster reputation", s.PostmasterReputation.ToString()),
            new("Cluster", s.ClusterEnabled ? "enabled" : "single-node"),
            new("Node", s.NodeName)
        ];
    }
}

public sealed record AnalyticsSnapshot(DateTimeOffset Utc, int QueuePending, int QueueProcessing, int QueueSent, int QueueFailed, int QueueBounced, int SpamSamples, int HamSamples, bool ClusterEnabled, string NodeName, int PostmasterReputation);
public sealed record AnalyticsMetric(string Name, string Value);
