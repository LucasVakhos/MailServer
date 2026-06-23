namespace GH.MailServer.Web.Services.Agents;

public sealed class AgentBranchService
{
    private readonly List<MailAgentProfile> _agents =
    [
        new("Inbox Steward", "Inbox", "Sort, summarize and escalate", 93, "Policy-bound"),
        new("Reply Pilot", "Outbound", "Draft safe answers and ask approval", 78, "Human-in-loop"),
        new("Threat Sentinel", "Security", "Detect phishing, spoofing and prompt injection", 88, "Autonomous quarantine"),
        new("Cluster Captain", "Infrastructure", "Suggest scaling and failover actions", 69, "Advisory")
    ];

    public AgentBranchSnapshot Snapshot()
    {
        var autonomy = _agents.Count == 0 ? 0 : Math.Round(_agents.Average(x => x.AutonomyPercent), 1);
        return new AgentBranchSnapshot(
            "Agent Branch / Autonomous Mail Agents",
            autonomy,
            _agents,
            [
                "No external send without policy approval",
                "Threat agent may quarantine but not delete",
                "Infrastructure agent recommends before mutating production",
                "All agent actions emit audit events"
            ],
            DateTimeOffset.UtcNow);
    }
}

public sealed record AgentBranchSnapshot(
    string Name,
    double AverageAutonomyPercent,
    IReadOnlyList<MailAgentProfile> Agents,
    IReadOnlyList<string> SafetyRules,
    DateTimeOffset UpdatedAtUtc);

public sealed record MailAgentProfile(string Name, string Domain, string Mission, int AutonomyPercent, string Mode);
