
public static class MailAiAgent
{
    public static string Analyze(string subject, string body, string from)
    {
        var text = (subject + body).ToLower();

        if (text.Contains("urgent")) return "HIGH";
        if (from.Contains("noreply")) return "LOW";
        return "NORMAL";
    }
}
