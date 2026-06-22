namespace GH.MailServer.Imap.Services;

public class ImapRfcService
{
    public string Capability() =>
        "* CAPABILITY IMAP4rev1 IDLE UIDPLUS MOVE NAMESPACE";

    public string Namespace() =>
        "* NAMESPACE (("" "/")) NIL NIL";

    public string List(string mailbox) =>
        $"* LIST (\\HasNoChildren) "/" {mailbox}";

    public string Lsub(string mailbox) =>
        $"* LSUB (\\Subscribed) "/" {mailbox}";

    public string UidFetch(int uid) =>
        $"* {uid} FETCH (UID {uid} FLAGS (\\Seen))";

    public string Expunge(int uid) =>
        $"* {uid} EXPUNGE";
}
