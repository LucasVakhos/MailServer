namespace GH.MailServer.Web.Services.Infrastructure;

public sealed class ReturnToEarthService
{
    private readonly List<InfrastructureUnit> _units =
    [
        new("Docker Compose cluster", "deploy/docker-compose.cluster.yml", "Ready", "Local multi-node simulation"),
        new("Kubernetes namespace", "deploy/k8s/namespace.yaml", "Ready", "gh-mail-cloud isolation"),
        new("SMTP deployment", "deploy/k8s/smtp-deployment.yaml", "Ready", "External SMTP edge"),
        new("Web deployment", "deploy/k8s/web-deployment.yaml", "Ready", "Admin and WebMail UI"),
        new("Observability", "deploy/k8s/observability.yaml", "Draft", "Prometheus/Grafana placeholders"),
        new("Runbook", "wwwroot/docs/stage8-earth-runbook.md", "Ready", "Operator checklist")
    ];

    public EarthDeploymentSnapshot Snapshot()
    {
        return new EarthDeploymentSnapshot(
            "Return-to-Earth / Production Landing Zone",
            _units,
            _units.Count(x => x.Status == "Ready"),
            _units.Count,
            [
                "Set real DNS records before public SMTP",
                "Mount persistent storage for mailboxes and queues",
                "Rotate API keys and DKIM private keys outside the repo",
                "Validate SPF/DKIM/DMARC before enabling outbound delivery"
            ],
            DateTimeOffset.UtcNow);
    }
}

public sealed record EarthDeploymentSnapshot(
    string Name,
    IReadOnlyList<InfrastructureUnit> Units,
    int ReadyUnits,
    int TotalUnits,
    IReadOnlyList<string> OperatorNotes,
    DateTimeOffset UpdatedAtUtc);

public sealed record InfrastructureUnit(string Name, string Path, string Status, string Notes);
