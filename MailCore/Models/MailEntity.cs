
public class MailEntity
{
    public string Id { get; set; }
    public string From { get; set; }
    public string To { get; set; }
    public string Subject { get; set; }
    public string Body { get; set; }
    public DateTime Date { get; set; }
    public bool IsRead { get; set; }

    public int PriorityScore { get; set; }
    public string ThreadKey { get; set; }
}
