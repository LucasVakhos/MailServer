namespace GH.MailServer.Web.Services;

public record SenderReputation(string Sender, int Score, int SpamCount, int HamCount);
