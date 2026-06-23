
public class MailNode
{
    public string Id { get; set; }
    public List<MailEntity> Inbox { get; set; } = new();
}
