namespace GH.MailServer.Imap.Services;

public class ImapRfcAdvancedService
{
    public string BodyStructure(int uid) =>
        $"* {uid} BODYSTRUCTURE ("TEXT" "PLAIN" ("CHARSET" "UTF-8") NIL NIL "7BIT" 1234 24)";

    public string UidStore(int uid, string flag) =>
        $"* {uid} FETCH (UID {uid} FLAGS ({flag}))";

    public string Append(string mailbox) =>
        $"OK [APPENDUID 1 100] APPEND completed";

    public string Move(int uid, string target) =>
        $"* OK UID {uid} moved to {target}";

    public string Search(string query) =>
        $"* SEARCH 1 2 3";
}
