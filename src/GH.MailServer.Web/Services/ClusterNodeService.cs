using Microsoft.Extensions.Options;

namespace GH.MailServer.Web.Services;

public sealed class ClusterNodeService(IOptions<WebMailOptions> options)
{
    private readonly WebMailOptions _options = options.Value;
    private readonly object _sync = new();
    private readonly Dictionary<string, ClusterNodeRow> _nodes = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<ClusterNodeRow> ListNodes()
    {
        lock (_sync)
        {
            EnsureLocalNode();
            return _nodes.Values.OrderByDescending(x => x.LastSeenUtc).ToList();
        }
    }

    public ClusterPlan GetPlan()
    {
        var nodes = ListNodes();
        var active = nodes.Count(x => x.IsActive);
        return new ClusterPlan(
            _options.ClusterEnabled,
            _options.NodeName,
            active,
            Math.Max(1, _options.QueueShardCount),
            _options.ClusterEnabled
                ? "Cluster mode enabled: queue shards can be assigned per node."
                : "Single-node mode: current worker owns all local queue folders.");
    }

    public void Heartbeat(string? nodeName = null)
    {
        lock (_sync)
        {
            var name = string.IsNullOrWhiteSpace(nodeName) ? _options.NodeName : nodeName.Trim();
            _nodes[name] = new ClusterNodeRow(name, Environment.MachineName, DateTimeOffset.UtcNow, true, "web+queue");
        }
    }

    public int GetShardForRecipient(string recipient)
    {
        var count = Math.Max(1, _options.QueueShardCount);
        return Math.Abs(StringComparer.OrdinalIgnoreCase.GetHashCode(recipient ?? "")) % count;
    }

    private void EnsureLocalNode()
    {
        if (!_nodes.ContainsKey(_options.NodeName))
            _nodes[_options.NodeName] = new ClusterNodeRow(_options.NodeName, Environment.MachineName, DateTimeOffset.UtcNow, true, "web+queue");
    }
}

public sealed record ClusterNodeRow(string NodeName, string Machine, DateTimeOffset LastSeenUtc, bool IsActive, string Roles);
public sealed record ClusterPlan(bool Enabled, string NodeName, int ActiveNodes, int QueueShards, string Notes);
