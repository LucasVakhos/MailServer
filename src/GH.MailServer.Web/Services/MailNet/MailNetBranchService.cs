namespace GH.MailServer.Web.Services.MailNet;

public sealed class MailNetBranchService
{
    private readonly List<GhmpNode> _nodes =
    [
        new("ghmp-eu-01", "EU", "Trusted", 0.97, 22, "PQ-Hybrid"),
        new("ghmp-us-01", "US", "Trusted", 0.93, 31, "PQ-Hybrid"),
        new("ghmp-lab-01", "LAB", "Sandbox", 0.81, 7, "Signed-TLS"),
        new("ghmp-private-01", "Private", "Sovereign", 0.99, 5, "AirGap Bridge")
    ];

    public MailNetBranchSnapshot Snapshot()
    {
        var trust = _nodes.Count == 0 ? 0 : Math.Round(_nodes.Average(x => x.TrustScore), 3);
        return new MailNetBranchSnapshot(
            "MailNet Branch / GHMP Transport Layer",
            "Email 2.0 overlay with signed packets, trust graph routing and encrypted relay mesh.",
            trust,
            _nodes,
            [
                new("HELLO", "Node discovery and signed identity exchange"),
                new("TRUST", "Trust graph score update"),
                new("RELAY", "Encrypted packet forwarding"),
                new("ACK", "Durable delivery acknowledgement")
            ],
            DateTimeOffset.UtcNow);
    }
}

public sealed record MailNetBranchSnapshot(
    string Name,
    string Mission,
    double AverageTrust,
    IReadOnlyList<GhmpNode> Nodes,
    IReadOnlyList<GhmpVerb> Verbs,
    DateTimeOffset UpdatedAtUtc);

public sealed record GhmpNode(string Id, string Region, string TrustTier, double TrustScore, int LatencyMs, string CryptoMode);
public sealed record GhmpVerb(string Name, string Meaning);
