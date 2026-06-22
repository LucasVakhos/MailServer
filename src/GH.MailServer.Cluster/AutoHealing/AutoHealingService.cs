
namespace GH.MailServer.Cluster.AutoHealing;

public class ClusterHealthMonitor
{
    public Dictionary<string,bool> Nodes = new();

    public void Report(string nodeId, bool alive)
    {
        Nodes[nodeId] = alive;
    }

    public List<string> GetFailedNodes()
    {
        return Nodes.Where(x => !x.Value).Select(x => x.Key).ToList();
    }
}

public class AutoHealingService
{
    public void Heal(string nodeId)
    {
        // stub: restart node / reassign partitions
        Console.WriteLine($"Healing node {nodeId}");
    }
}
