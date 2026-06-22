using System.Text.Json;
using GH.MailServer.Web.Services;
using Microsoft.Extensions.Options;

namespace GH.MailServer.Web.Services.Cluster;

public sealed class ClusterMetricsService(IOptions<WebMailOptions> options, QueueDashboardService queue)
{
    private readonly WebMailOptions _options = options.Value;

    public ClusterMetricsView GetSnapshot()
    {
        var counters = queue.Counters();
        var smtp = ReadSmtpSnapshot();
        var map = smtp?.Counters ?? new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        return new ClusterMetricsView(
            NodeName: _options.NodeName,
            HostName: string.IsNullOrWhiteSpace(smtp?.HostName) ? _options.HeloName : smtp!.HostName,
            UpdatedUtc: smtp?.UpdatedUtc ?? DateTimeOffset.MinValue,
            Pending: counters.Pending,
            Processing: counters.Processing,
            Sent: counters.Sent,
            Failed: counters.Failed,
            Bounced: counters.Bounced,
            Connections: Get(map, "smtp.connections"),
            Accepted: Get(map, "smtp.accepted"),
            GreylistDeferrals: Get(map, "smtp.greylist.deferrals"),
            RblRejects: Get(map, "smtp.rbl.rejects"),
            SpfRejects: Get(map, "smtp.spf.rejects"),
            DmarcRejects: Get(map, "smtp.dmarc.rejects"));
    }

    private SmtpClusterMetricsSnapshot? ReadSmtpSnapshot()
    {
        var path = ResolveMetricsPath();
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<SmtpClusterMetricsSnapshot>(File.ReadAllText(path), JsonOptions.Default);
        }
        catch
        {
            return null;
        }
    }

    private string ResolveMetricsPath()
    {
        if (!string.IsNullOrWhiteSpace(_options.ClusterMetricsPath))
            return Path.GetFullPath(_options.ClusterMetricsPath);

        var queueRoot = Path.GetFullPath(_options.QueuePath);
        var smtpRoot = Directory.GetParent(queueRoot)?.FullName ?? queueRoot;
        return Path.Combine(smtpRoot, "cluster-metrics.json");
    }

    private static long Get(Dictionary<string, long> map, string key) => map.TryGetValue(key, out var value) ? value : 0;
}

public sealed record ClusterMetricsView(
    string NodeName,
    string HostName,
    DateTimeOffset UpdatedUtc,
    int Pending,
    int Processing,
    int Sent,
    int Failed,
    int Bounced,
    long Connections,
    long Accepted,
    long GreylistDeferrals,
    long RblRejects,
    long SpfRejects,
    long DmarcRejects);

public sealed class SmtpClusterMetricsSnapshot
{
    public string HostName { get; set; } = "";
    public DateTimeOffset StartedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public Dictionary<string, long> Counters { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
