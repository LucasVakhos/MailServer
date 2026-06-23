using System.Collections.Concurrent;

namespace GH.MailServer.Web.Services.Cluster;

public sealed class HighAvailabilityService
{
    private readonly ConcurrentDictionary<string, HaClusterNode> _nodes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<HaFailoverEvent> _events = new();
    private readonly ConcurrentDictionary<string, GeoReplicationLink> _replication = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, MailShard> _shards = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _localNode;

    public HighAvailabilityService()
    {
        _localNode = Environment.GetEnvironmentVariable("GHMAIL_NODE")
            ?? Environment.MachineName
            ?? "node-local";

        RegisterNode(new HaClusterNode(_localNode, Environment.MachineName ?? _localNode, "primary", "smtp,web,queue,storage", "eu-west", true, DateTimeOffset.UtcNow, 0, 0, 0, "Local node"));
        RegisterNode(new HaClusterNode("ghmail-eu-standby-01", "standby-eu-01", "standby", "smtp,queue,storage", "eu-west", true, DateTimeOffset.UtcNow.AddSeconds(-18), 12, 3, 0, "Warm standby"));
        RegisterNode(new HaClusterNode("ghmail-us-dr-01", "dr-us-01", "replica", "storage,analytics", "us-east", true, DateTimeOffset.UtcNow.AddSeconds(-42), 128, 18, 0, "Disaster recovery replica"));

        _replication["eu-west=>us-east"] = new GeoReplicationLink("eu-west", "us-east", "async", true, 128, 2_184_992, DateTimeOffset.UtcNow.AddSeconds(-11), "healthy");
        _replication["eu-west=>eu-central"] = new GeoReplicationLink("eu-west", "eu-central", "sync", true, 7, 2_184_992, DateTimeOffset.UtcNow.AddSeconds(-3), "healthy");
        _replication["us-east=>eu-west"] = new GeoReplicationLink("us-east", "eu-west", "async", true, 221, 2_184_730, DateTimeOffset.UtcNow.AddSeconds(-27), "catching-up");

        _shards["queue-00"] = new MailShard("queue-00", _localNode, "ghmail-eu-standby-01", 0, 31, 18_420, "active");
        _shards["queue-01"] = new MailShard("queue-01", _localNode, "ghmail-eu-standby-01", 32, 63, 14_902, "active");
        _shards["archive-00"] = new MailShard("archive-00", "ghmail-us-dr-01", _localNode, 0, 255, 2_184_992, "replicated");

        _events.Enqueue(new HaFailoverEvent(DateTimeOffset.UtcNow.AddMinutes(-24), "bootstrap", _localNode, "Cluster control plane initialized", "info"));
    }

    public HaClusterSnapshot Snapshot()
    {
        var now = DateTimeOffset.UtcNow;
        var nodes = _nodes.Values
            .Select(x => x with { IsOnline = x.LastSeenUtc > now.AddMinutes(-2) })
            .OrderByDescending(x => x.Role == "primary")
            .ThenBy(x => x.Region)
            .ThenBy(x => x.Name)
            .ToList();

        var primary = nodes.FirstOrDefault(x => x.Role == "primary" && x.IsOnline) ?? nodes.FirstOrDefault(x => x.IsOnline);
        var quorum = nodes.Count(x => x.IsOnline) >= Math.Max(1, (nodes.Count / 2) + 1);
        var lag = _replication.Values.Any() ? _replication.Values.Max(x => x.LagSeconds) : 0;
        var health = quorum && lag < 300 ? "healthy" : quorum ? "degraded" : "quorum-lost";

        return new HaClusterSnapshot(
            health,
            primary?.Name ?? "none",
            quorum,
            nodes.Count,
            nodes.Count(x => x.IsOnline),
            lag,
            nodes,
            _replication.Values.OrderBy(x => x.SourceRegion).ThenBy(x => x.TargetRegion).ToList(),
            _shards.Values.OrderBy(x => x.Name).ToList(),
            _events.Reverse().Take(25).ToList());
    }

    public HaClusterNode Heartbeat(string? node = null, string? region = null, string? role = null, string? roles = null)
    {
        var name = string.IsNullOrWhiteSpace(node) ? _localNode : node.Trim();
        var current = _nodes.TryGetValue(name, out var existing)
            ? existing
            : new HaClusterNode(name, name, role ?? "worker", roles ?? "smtp,queue", region ?? "local", true, DateTimeOffset.UtcNow, 0, 0, 0, "Registered by heartbeat");

        var updated = current with
        {
            Region = string.IsNullOrWhiteSpace(region) ? current.Region : region.Trim(),
            Role = string.IsNullOrWhiteSpace(role) ? current.Role : role.Trim(),
            Roles = string.IsNullOrWhiteSpace(roles) ? current.Roles : roles.Trim(),
            IsOnline = true,
            LastSeenUtc = DateTimeOffset.UtcNow,
            QueueDepth = Math.Max(0, current.QueueDepth + Random.Shared.Next(-40, 60)),
            CpuPercent = Math.Clamp(current.CpuPercent + Random.Shared.Next(-5, 8), 0, 100),
            MemoryPercent = Math.Clamp(current.MemoryPercent + Random.Shared.Next(-3, 4), 0, 100)
        };

        _nodes[name] = updated;
        return updated;
    }

    public HaFailoverPlan BuildFailoverPlan(string? failedNode = null)
    {
        var snapshot = Snapshot();
        var source = string.IsNullOrWhiteSpace(failedNode) ? snapshot.LeaderNode : failedNode.Trim();
        var target = snapshot.Nodes.FirstOrDefault(x => x.Name != source && x.IsOnline && x.Role is "standby" or "replica")
            ?? snapshot.Nodes.FirstOrDefault(x => x.Name != source && x.IsOnline);

        var steps = new[]
        {
            "Freeze queue claims on failed node",
            "Promote replicated queue shards",
            "Move SMTP relay leases",
            "Switch API and web traffic to healthy node",
            "Replay journal tail and verify archive chain",
            "Emit failover.completed webhook event"
        };

        return new HaFailoverPlan(source, target?.Name ?? "no-target", target?.Region ?? "unknown", target is not null, TimeSpan.FromMinutes(target is null ? 0 : 3), steps);
    }

    public HaFailoverEvent Promote(string failedNode)
    {
        var plan = BuildFailoverPlan(failedNode);
        var ev = new HaFailoverEvent(DateTimeOffset.UtcNow, "failover.promote", plan.TargetNode, plan.CanPromote
            ? $"Promoted {plan.TargetNode} after {plan.SourceNode} failure."
            : $"No healthy promotion target for {plan.SourceNode}.", plan.CanPromote ? "warning" : "critical");
        _events.Enqueue(ev);
        TrimEvents();
        return ev;
    }

    private void RegisterNode(HaClusterNode node) => _nodes[node.Name] = node;

    private void TrimEvents()
    {
        while (_events.Count > 100 && _events.TryDequeue(out _)) { }
    }
}

public sealed record HaClusterSnapshot(string Health, string LeaderNode, bool Quorum, int TotalNodes, int OnlineNodes, int MaxReplicationLagSeconds, IReadOnlyList<HaClusterNode> Nodes, IReadOnlyList<GeoReplicationLink> Replication, IReadOnlyList<MailShard> Shards, IReadOnlyList<HaFailoverEvent> Events);
public sealed record HaClusterNode(string Name, string Machine, string Role, string Roles, string Region, bool IsOnline, DateTimeOffset LastSeenUtc, int ReplicationLagSeconds, int CpuPercent, int MemoryPercent, string Notes)
{
    public int QueueDepth { get; init; }
}
public sealed record GeoReplicationLink(string SourceRegion, string TargetRegion, string Mode, bool Enabled, int LagSeconds, long ReplicatedObjects, DateTimeOffset LastSyncUtc, string Status);
public sealed record MailShard(string Name, string PrimaryNode, string ReplicaNode, int RangeStart, int RangeEnd, int ObjectCount, string Status);
public sealed record HaFailoverEvent(DateTimeOffset CreatedUtc, string Type, string Node, string Message, string Severity);
public sealed record HaFailoverPlan(string SourceNode, string TargetNode, string TargetRegion, bool CanPromote, TimeSpan EstimatedRto, IReadOnlyList<string> Steps);
