
public class ClusterIngress
{
    private readonly ClusterRouter _router;

    public ClusterIngress(ClusterRouter router)
    {
        _router = router;
    }

    public void Deliver(MailEntity mail)
    {
        _router.Route(mail).Inbox.Add(mail);
    }
}
