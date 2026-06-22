
namespace GH.MailServer.Cluster.Raft;

public enum NodeState { Follower, Candidate, Leader }

public record LogEntry(long Index, string Term, string Command);

public class RaftNode
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public int CurrentTerm { get; set; }
    public string? VotedFor { get; set; }
    public NodeState State { get; set; } = NodeState.Follower;

    public List<LogEntry> Log { get; } = new();

    public void StartElection()
    {
        State = NodeState.Candidate;
        CurrentTerm++;
        VotedFor = Id;
    }

    public bool RequestVote(int term, string candidateId)
    {
        if (term < CurrentTerm) return false;
        if (VotedFor == null || VotedFor == candidateId)
        {
            VotedFor = candidateId;
            CurrentTerm = term;
            return true;
        }
        return false;
    }

    public void AppendEntries(string command)
    {
        Log.Add(new LogEntry(Log.Count + 1, CurrentTerm.ToString(), command));
    }
}
