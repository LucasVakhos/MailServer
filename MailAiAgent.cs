public static class MailAiAgent
{
    public static MailAgentDecision Think(MailEntity m)
    {
        var text = (m.Subject + m.Body).ToLower();

        return new MailAgentDecision
        {
            ShouldReply = text.Contains("please") || text.Contains("can you"),
            ShouldArchive = m.From.Contains("noreply"),
            ShouldMarkImportant = text.Contains("urgent"),
            SuggestedReply = "Auto reply generated"
        };
    }
}
