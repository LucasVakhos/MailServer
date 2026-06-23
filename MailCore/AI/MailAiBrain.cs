
public static class MailAiBrain
{
    public static MailEnvelope Process(MailEntity mail)
    {
        var text = (mail.Subject + mail.Body).ToLower();

        mail.PriorityScore =
            text.Contains("urgent") ? 80 :
            text.Contains("invoice") ? 60 :
            10;

        mail.ThreadKey = mail.From + ":" + mail.Subject.Replace("Re:", "").Trim();

        return new MailEnvelope
        {
            Mail = mail,
            Category =
                text.Contains("invoice") ? "Finance" :
                text.Contains("error") ? "System" :
                "General",
            Summary = mail.Body?.Length > 120 ? mail.Body[..120] : mail.Body
        };
    }
}
