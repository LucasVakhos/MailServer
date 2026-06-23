using System.Collections.Concurrent;

namespace GH.MailServer.Web.Services.Cloud;

public enum CloudRegionStatus { Active, Degraded, Standby, Offline }
public enum WorkerKind { Smtp, Queue, Api, Storage, Relay }
public enum TenantPlanKind { Free, Pro, Business, Enterprise }
public enum ProvisioningState { Pending, Running, Completed, Failed }

public sealed record CloudRegion(string Id, string Name, string Location, CloudRegionStatus Status, bool Primary, int Nodes, double Cpu, double Ram, int QueueDepth, double LatencyMs, DateTimeOffset UpdatedUtc);
public sealed record ScalingTarget(WorkerKind Kind, string Region, int MinReplicas, int DesiredReplicas, int MaxReplicas, double CpuTarget, int QueueTarget, string Reason);
public sealed record TenantPlan(TenantPlanKind Kind, int MessagesPerDay, int StorageGb, int ApiCallsPerDay, int RelayAuthPerDay, decimal MonthlyPrice, string Features);
public sealed record UsageMeter(string Tenant, DateTimeOffset PeriodStartUtc, long Sent, long StoredBytes, long ApiCalls, long RelayAuth, long Opened, long Clicked, long Bounced, long Complaints, long Retried);
public sealed record BillingLine(string Tenant, TenantPlanKind Plan, decimal Messages, decimal Storage, decimal Api, decimal Relay, decimal Total, string Currency);
public sealed record ProvisioningJob(string Id, string Tenant, string Region, TenantPlanKind Plan, ProvisioningState State, int Percent, string CurrentStep, DateTimeOffset CreatedUtc, DateTimeOffset UpdatedUtc);
public sealed record DisasterRecoveryPlan(string Id, string PrimaryRegion, string StandbyRegion, string Status, int RpoSeconds, int RtoSeconds, string NextAction, DateTimeOffset UpdatedUtc);
public sealed record CloudControlSnapshot(IReadOnlyList<CloudRegion> Regions, IReadOnlyList<ScalingTarget> Scaling, IReadOnlyList<TenantPlan> Plans, IReadOnlyList<UsageMeter> Usage, IReadOnlyList<BillingLine> Billing, IReadOnlyList<ProvisioningJob> Provisioning, DisasterRecoveryPlan DisasterRecovery, DateTimeOffset Utc);

public sealed class CloudControlPlaneService
{
    private readonly object _lock = new();
    private readonly List<CloudRegion> _regions = [];
    private readonly List<ScalingTarget> _scaling = [];
    private readonly List<TenantPlan> _plans = [];
    private readonly List<UsageMeter> _usage = [];
    private readonly ConcurrentDictionary<string, ProvisioningJob> _jobs = new(StringComparer.OrdinalIgnoreCase);
    private DisasterRecoveryPlan _dr;

    public CloudControlPlaneService()
    {
        var now = DateTimeOffset.UtcNow;
        _regions.AddRange([
            new("eu-west", "Europe West", "Amsterdam / Frankfurt", CloudRegionStatus.Active, true, 6, 42.5, 58.3, 128, 24.5, now),
            new("us-east", "US East", "Virginia", CloudRegionStatus.Active, false, 4, 37.2, 49.1, 84, 38.8, now),
            new("asia-sg", "Asia Singapore", "Singapore", CloudRegionStatus.Standby, false, 3, 21.4, 33.8, 12, 71.2, now),
            new("cold-dr", "Cold DR", "Backup pool", CloudRegionStatus.Standby, false, 1, 7.3, 12.0, 0, 110.0, now)
        ]);

        _scaling.AddRange([
            new(WorkerKind.Smtp, "eu-west", 2, 5, 16, 65, 500, "EU primary handles most relay traffic."),
            new(WorkerKind.Queue, "eu-west", 2, 4, 12, 60, 250, "Queue depth is above warm baseline."),
            new(WorkerKind.Api, "eu-west", 2, 3, 10, 70, 0, "Public API p95 latency is stable."),
            new(WorkerKind.Storage, "us-east", 1, 2, 8, 75, 0, "Object restore jobs available in secondary region."),
            new(WorkerKind.Relay, "asia-sg", 1, 1, 6, 60, 100, "Standby relay pool kept warm.")
        ]);

        _plans.AddRange([
            new(TenantPlanKind.Free, 1000, 1, 10000, 1000, 0, "Sandbox, basic API, local relay"),
            new(TenantPlanKind.Pro, 50000, 25, 500000, 100000, 29, "Dedicated API keys, webhooks, warmup"),
            new(TenantPlanKind.Business, 500000, 250, 5000000, 1000000, 199, "Deliverability engine, HA storage, priority relay"),
            new(TenantPlanKind.Enterprise, 5000000, 5000, 50000000, 10000000, 999, "Multi-region, compliance, legal hold, custom SLA")
        ]);

        _usage.AddRange([
            new("default", now.AddDays(-30), 154230, 82L * 1024 * 1024 * 1024, 921000, 240000, 88000, 14300, 2100, 14, 930),
            new("marketing", now.AddDays(-30), 861000, 230L * 1024 * 1024 * 1024, 2310000, 620000, 412000, 78100, 14300, 97, 4380),
            new("transactional", now.AddDays(-30), 1220000, 96L * 1024 * 1024 * 1024, 5800000, 1480000, 902000, 121000, 4200, 9, 720)
        ]);

        _dr = new("dr-eu-us-001", "eu-west", "us-east", "Ready", 60, 300, "Keep WAL shipping and object replication green.", now);
    }

    public CloudControlSnapshot Snapshot()
    {
        lock (_lock)
        {
            return new CloudControlSnapshot(_regions.ToList(), _scaling.ToList(), _plans.ToList(), _usage.ToList(), Billing(), _jobs.Values.OrderByDescending(x => x.UpdatedUtc).ToList(), _dr, DateTimeOffset.UtcNow);
        }
    }

    public IReadOnlyList<BillingLine> Billing()
    {
        var planByTenant = new Dictionary<string, TenantPlanKind>(StringComparer.OrdinalIgnoreCase)
        {
            ["default"] = TenantPlanKind.Pro,
            ["marketing"] = TenantPlanKind.Business,
            ["transactional"] = TenantPlanKind.Enterprise
        };
        return _usage.Select(u =>
        {
            var plan = planByTenant.GetValueOrDefault(u.Tenant, TenantPlanKind.Free);
            var messages = Math.Round(u.Sent / 1000m * 0.45m, 2);
            var storage = Math.Round(u.StoredBytes / 1024m / 1024m / 1024m * 0.08m, 2);
            var api = Math.Round(u.ApiCalls / 100000m * 1.20m, 2);
            var relay = Math.Round(u.RelayAuth / 10000m * 0.05m, 2);
            return new BillingLine(u.Tenant, plan, messages, storage, api, relay, messages + storage + api + relay, "EUR");
        }).ToList();
    }

    public ProvisioningJob Provision(string tenant, string region, TenantPlanKind plan)
    {
        tenant = string.IsNullOrWhiteSpace(tenant) ? "new-tenant" : tenant.Trim().ToLowerInvariant();
        region = string.IsNullOrWhiteSpace(region) ? "eu-west" : region.Trim().ToLowerInvariant();
        var now = DateTimeOffset.UtcNow;
        var job = new ProvisioningJob(Guid.NewGuid().ToString("N"), tenant, region, plan, ProvisioningState.Completed, 100,
            "Tenant, domain, API key, relay node, storage bucket and DKIM selector provisioned.", now, now);
        _jobs[job.Id] = job;
        lock (_lock)
        {
            if (_usage.All(x => !x.Tenant.Equals(tenant, StringComparison.OrdinalIgnoreCase)))
                _usage.Add(new UsageMeter(tenant, now.AddDays(-1), 0, 0, 0, 0, 0, 0, 0, 0, 0));
        }
        return job;
    }

    public ScalingTarget Scale(WorkerKind kind, string region, int desiredReplicas, string? reason)
    {
        region = string.IsNullOrWhiteSpace(region) ? "eu-west" : region.Trim().ToLowerInvariant();
        desiredReplicas = Math.Clamp(desiredReplicas, 1, 64);
        lock (_lock)
        {
            var existing = _scaling.FirstOrDefault(x => x.Kind == kind && x.Region.Equals(region, StringComparison.OrdinalIgnoreCase));
            var target = new ScalingTarget(kind, region, 1, desiredReplicas, Math.Max(desiredReplicas, existing?.MaxReplicas ?? desiredReplicas), existing?.CpuTarget ?? 65, existing?.QueueTarget ?? 250, reason ?? "Manual control-plane scale request.");
            if (existing is not null) _scaling.Remove(existing);
            _scaling.Add(target);
            return target;
        }
    }

    public DisasterRecoveryPlan Failover(string targetRegion)
    {
        targetRegion = string.IsNullOrWhiteSpace(targetRegion) ? _dr.StandbyRegion : targetRegion.Trim().ToLowerInvariant();
        lock (_lock)
        {
            _dr = _dr with { PrimaryRegion = targetRegion, StandbyRegion = _dr.PrimaryRegion, Status = "Failover promoted", NextAction = "Verify MX routing, relay pools and storage restore jobs.", UpdatedUtc = DateTimeOffset.UtcNow };
            for (var i = 0; i < _regions.Count; i++)
                _regions[i] = _regions[i] with { Primary = _regions[i].Id.Equals(targetRegion, StringComparison.OrdinalIgnoreCase), Status = _regions[i].Id.Equals(targetRegion, StringComparison.OrdinalIgnoreCase) ? CloudRegionStatus.Active : _regions[i].Status, UpdatedUtc = DateTimeOffset.UtcNow };
            return _dr;
        }
    }
}
