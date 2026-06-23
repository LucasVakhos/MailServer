using GH.MailServer.Web.Services.Agents;
using GH.MailServer.Web.Services.Creation;
using GH.MailServer.Web.Services.Infrastructure;
using GH.MailServer.Web.Services.MailNet;

namespace GH.MailServer.Web.Services;

public sealed class TrinityBranchService(
    CreationBranchService creation,
    ReturnToEarthService earth,
    AgentBranchService agents,
    MailNetBranchService mailNet)
{
    public TrinityBranchSnapshot Snapshot()
    {
        var c = creation.Snapshot();
        var e = earth.Snapshot();
        var a = agents.Snapshot();
        var m = mailNet.Snapshot();
        var score = (c.ReadinessPercent + ((double)e.ReadyUnits / Math.Max(1, e.TotalUnits) * 100) + a.AverageAutonomyPercent + (m.AverageTrust * 100)) / 4;

        return new TrinityBranchSnapshot(
            "Stage 13 / Branch Fusion",
            "Creation + Return-to-Earth + Agents + MailNet are tracked as one production evolution board.",
            Math.Round(score, 1),
            c,
            e,
            a,
            m,
            DateTimeOffset.UtcNow);
    }
}

public sealed record TrinityBranchSnapshot(
    string Version,
    string Mission,
    double FusionScore,
    CreationBranchSnapshot Creation,
    EarthDeploymentSnapshot Earth,
    AgentBranchSnapshot Agents,
    MailNetBranchSnapshot MailNet,
    DateTimeOffset UpdatedAtUtc);
