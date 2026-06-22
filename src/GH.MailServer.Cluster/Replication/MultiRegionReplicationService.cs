
namespace GH.MailServer.Cluster.Replication;

public class RegionNode
{
    public string Region { get; set; } = "eu-west";
    public string NodeId { get; set; } = Guid.NewGuid().ToString();
    public string Endpoint { get; set; } = "http://localhost:5000";
    public bool IsActive { get; set; } = true;
}

public class ReplicationEvent
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Mailbox { get; set; } = "";
    public string Payload { get; set; } = "";
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    public string Region { get; set; } = "eu-west";
}

public class MultiRegionReplicationService
{
    private readonly List<RegionNode> _nodes = new();

    public void Register(RegionNode node)
    {
        _nodes.Add(node);
    }

    public IEnumerable<RegionNode> GetNodes() => _nodes;

    // naive fan-out replication
    public Task ReplicateAsync(ReplicationEvent evt)
    {
        foreach (var node in _nodes.Where(n => n.IsActive))
        {
            // future: HTTP/gRPC sync
            Console.WriteLine($"Replicating {evt.Id} to {node.Region}:{node.Endpoint}");
        }
        return Task.CompletedTask;
    }

    // conflict resolution stub (last-write-wins)
    public ReplicationEvent Resolve(ReplicationEvent a, ReplicationEvent b)
    {
        return a.Timestamp >= b.Timestamp ? a : b;
    }
}
