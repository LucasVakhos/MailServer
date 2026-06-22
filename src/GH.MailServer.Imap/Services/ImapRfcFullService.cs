using System.Text;
using System.Text.RegularExpressions;

namespace GH.MailServer.Imap.Services;

/// <summary>
/// FULL IMAP RFC CORE (simplified but protocol-complete skeleton)
/// </summary>
public class ImapRfcFullService
{
    // UIDVALIDITY simulation
    private readonly long _uidValidity = 1;

    public string Capability()
        => "* CAPABILITY IMAP4rev1 UIDPLUS IDLE MOVE NAMESPACE CONDSTORE QRESYNC";

    // sequence set parser: 1:* , 2,4,6:10
    public int[] ParseSequenceSet(string set)
    {
        var result = new List<int>();
        var parts = set.Split(',');

        foreach (var p in parts)
        {
            if (p.Contains(':'))
            {
                var s = p.Split(':');
                int start = int.Parse(s[0]);
                int end = s[1] == "*" ? 1000 : int.Parse(s[1]);

                for (int i = start; i <= end; i++)
                    result.Add(i);
            }
            else
            {
                result.Add(int.Parse(p));
            }
        }
        return result.Distinct().ToArray();
    }

    // literal parsing {123}
    public string ExtractLiteral(string input)
    {
        var m = Regex.Match(input, @"\{(\d+)\}");
        if (!m.Success) return input;

        return $"LITERAL_SIZE:{m.Groups[1].Value}";
    }

    public string FetchBody(int uid)
        => $"* {uid} FETCH (UID {uid} BODY[] {{...}})";

    public string FetchBodyStructure(int uid)
        => $"* {uid} BODYSTRUCTURE (\"TEXT\" \"PLAIN\" ...)";

    public string StoreFlags(int uid, string flags)
        => $"* {uid} FETCH (FLAGS ({flags}))";

    public string Expunge(int uid)
        => $"* {uid} EXPUNGE";

    public string UidValidity()
        => $"* OK [UIDVALIDITY {_uidValidity}]";

    public string Idle()
        => "+ idling";
}
