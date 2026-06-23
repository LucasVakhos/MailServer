namespace GH.MailServer.Web.Services.Creation;

public sealed class CreationBranchService
{
    private readonly List<DigitalLifeSeed> _seeds =
    [
        new("Mail-Agent-Seed", "Autonomous assistant", "Learns inbox intent and proposes safe actions", 82, "Sandbox"),
        new("Protocol-Seed", "Protocol evolution", "Tests new relay rules before GHMP rollout", 67, "Simulation"),
        new("World-Seed", "Synthetic tenant world", "Creates test tenants, rules, load and threat events", 74, "Lab"),
        new("Economy-Seed", "Trust economy", "Balances priority credits, reputation and abuse resistance", 71, "Draft")
    ];

    public CreationBranchSnapshot Snapshot()
    {
        var readiness = _seeds.Count == 0 ? 0 : (int)Math.Round(_seeds.Average(x => x.ReadinessPercent));
        return new CreationBranchSnapshot(
            "Creation Branch / Digital Life Factory",
            "Controlled generation of agents, protocols, worlds and mail economies.",
            readiness,
            _seeds,
            [
                "Generate only in sandbox first",
                "Require tenant policy guardrails",
                "Promote to production through audit + human approval",
                "Keep rollback manifest for every generated artifact"
            ],
            DateTimeOffset.UtcNow);
    }
}

public sealed record CreationBranchSnapshot(
    string Name,
    string Mission,
    int ReadinessPercent,
    IReadOnlyList<DigitalLifeSeed> Seeds,
    IReadOnlyList<string> Guardrails,
    DateTimeOffset UpdatedAtUtc);

public sealed record DigitalLifeSeed(string Name, string Kind, string Purpose, int ReadinessPercent, string Stage);
