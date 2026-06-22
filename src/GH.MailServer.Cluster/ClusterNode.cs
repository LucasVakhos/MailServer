
namespace GH.MailServer.Cluster;

public class ClusterNode
{
    public string NodeId { get; set; } = Guid.NewGuid().ToString();
    public string Address { get; set; } = "localhost";
    public int Port { get; set; } = 143;

    public bool IsActive { get; set; } = true;
}

public class ClusterRegistry
{
    private readonly List<ClusterNode> _nodes = new();

    public void Register(ClusterNode node)
    {
        _nodes.Add(node);
    }

    public IEnumerable<ClusterNode> GetNodes() => _nodes;
}
