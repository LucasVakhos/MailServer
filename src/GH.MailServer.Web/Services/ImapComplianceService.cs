namespace GH.MailServer.Web.Services;

public partial class ImapComplianceService
{
    private static readonly ImapCapabilityRow[] Capabilities =
    [
        new("LOGIN", "Authentication", "Implemented as shared AuthService/DomainService hook", true),
        new("SELECT", "Mailbox selection", "Maps IMAP folder to MailStoreWebService folder", true),
        new("FETCH FLAGS", "Flag sync", "Read/star metadata exists; IMAP flag adapter planned", true),
        new("FETCH BODY[]", "Raw RFC822 fetch", "MailMessageView.Raw already stores raw .eml", true),
        new("SEARCH", "Server-side search", "Basic from/subject/body search exists in mailbox list", true),
        new("STORE", "Flag mutation", "Seen/Flagged supported via metadata", true),
        new("EXPUNGE", "Permanent delete", "Trash + permanent delete available", true),
        new("IDLE", "Realtime push", "EventBus/notification hook planned for protocol service", false),
        new("BODYSTRUCTURE", "MIME tree", "MIME engine has a first parser; full tree planned", false),
        new("UIDPLUS", "Stable UIDs", "Requires UID validity file per mailbox", false)
    ];

    public IReadOnlyList<ImapCapabilityRow> GetCapabilities() => Capabilities;

    public ImapReadiness GetReadiness()
    {
        var done = Capabilities.Count(x => x.IsReady);
        return new ImapReadiness(done, Capabilities.Length, (int)Math.Round(done * 100.0 / Capabilities.Length));
    }
}

public sealed record ImapCapabilityRow(string Name, string Area, string Status, bool IsReady);
public sealed record ImapReadiness(int Ready, int Total, int Percent);
