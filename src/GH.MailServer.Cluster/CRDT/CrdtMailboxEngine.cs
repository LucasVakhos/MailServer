
namespace GH.MailServer.Cluster.CRDT;

// CRDT mailbox entry
public class CrdtMessage
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Body { get; set; } = "";
    public Dictionary<string,int> VectorClock { get; set; } = new();
}

// Merge engine (LWW + vector dominance hybrid)
public class CrdtMailboxEngine
{
    public CrdtMessage Merge(CrdtMessage a, CrdtMessage b)
    {
        // simple dominance check
        if (Dominates(a.VectorClock, b.VectorClock)) return a;
        if (Dominates(b.VectorClock, a.VectorClock)) return b;

        // conflict -> merge
        return new CrdtMessage
        {
            Id = a.Id,
            Body = a.Body + "\n---MERGED---\n" + b.Body,
            VectorClock = MergeClocks(a.VectorClock, b.VectorClock)
        };
    }

    private bool Dominates(Dictionary<string,int> a, Dictionary<string,int> b)
    {
        bool greater = false;
        foreach (var k in a.Keys)
        {
            if (!b.ContainsKey(k)) continue;
            if (a[k] < b[k]) return false;
            if (a[k] > b[k]) greater = true;
        }
        return greater;
    }

    private Dictionary<string,int> MergeClocks(Dictionary<string,int> a, Dictionary<string,int> b)
    {
        var result = new Dictionary<string,int>();
        foreach (var k in a.Keys.Union(b.Keys))
        {
            result[k] = Math.Max(a.GetValueOrDefault(k), b.GetValueOrDefault(k));
        }
        return result;
    }
}
