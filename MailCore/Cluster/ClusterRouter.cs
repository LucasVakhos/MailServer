
public class ClusterRouter
{
    private readonly List<MailNode> _nodes;

    public ClusterRouter(List<MailNode> nodes)
    {
        _nodes = nodes;
    }

    public MailNode Route(MailEntity mail)
    {
        return _nodes[Math.Abs(mail.To.GetHashCode()) % _nodes.Count];
    }
}
