using System.Collections.Concurrent;

namespace GH.MailServer.Web.Services.Telemetry;

public sealed class TelemetryService
{
    private readonly ConcurrentQueue<TraceSpan> _spans = new();
    private readonly ConcurrentQueue<MetricPoint> _metrics = new();
    private readonly ConcurrentQueue<LogEvent> _logs = new();
    private readonly ConcurrentQueue<AnomalyEvent> _anomalies = new();
    private readonly List<SloDefinition> _slos = new()
    {
        new("delivery-latency", "Delivery latency", "delivery.p95.ms", "<", 3000, "healthy"),
        new("queue-lag", "Queue lag", "queue.lag.ms", "<", 1000, "healthy"),
        new("api-p95", "API p95 latency", "api.p95.ms", "<", 250, "warning"),
        new("uptime", "Platform uptime", "platform.uptime.percent", ">", 99.99, "healthy")
    };

    private readonly object _sync = new();

    public TelemetryService()
    {
        Seed();
    }

    public TelemetrySnapshot GetSnapshot()
    {
        var now = DateTimeOffset.UtcNow;
        EmitMetric("smtp.sessions.sec", 14 + Math.Sin(now.Second / 10d) * 3, "smtp", "eu-west");
        EmitMetric("queue.depth", 120 + now.Second % 17, "queue", "eu-west");
        EmitMetric("delivery.p95.ms", 540 + now.Second * 4, "delivery", "eu-west");
        EmitMetric("api.p95.ms", 120 + now.Second % 40, "api", "eu-west");

        return new TelemetrySnapshot(
            StartedUtc: now.AddHours(-6),
            CorrelationId: $"gh-{now:yyyyMMddHHmmss}",
            Health: CalculateHealth(),
            Spans: _spans.TakeLastSafe(40).Reverse().ToList(),
            Metrics: _metrics.TakeLastSafe(80).Reverse().ToList(),
            Logs: _logs.TakeLastSafe(80).Reverse().ToList(),
            Slos: EvaluateSlos(),
            Anomalies: _anomalies.TakeLastSafe(30).Reverse().ToList());
    }

    public IReadOnlyList<TraceSpan> GetTraces(string? messageId = null, string? pipeline = null)
    {
        var query = _spans.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(messageId)) query = query.Where(x => x.MessageId.Contains(messageId, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(pipeline)) query = query.Where(x => x.Pipeline.Equals(pipeline, StringComparison.OrdinalIgnoreCase));
        return query.OrderByDescending(x => x.StartUtc).Take(100).ToList();
    }

    public IReadOnlyList<MetricPoint> GetMetrics(string? name = null, string? region = null)
    {
        var query = _metrics.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(name)) query = query.Where(x => x.Name.Contains(name, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(region)) query = query.Where(x => x.Region.Equals(region, StringComparison.OrdinalIgnoreCase));
        return query.OrderByDescending(x => x.TimestampUtc).Take(200).ToList();
    }

    public IReadOnlyList<LogEvent> GetLogs(string? severity = null, string? tenant = null, string? messageId = null)
    {
        var query = _logs.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(severity)) query = query.Where(x => x.Severity.Equals(severity, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(tenant)) query = query.Where(x => x.TenantId.Equals(tenant, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(messageId)) query = query.Where(x => x.MessageId.Contains(messageId, StringComparison.OrdinalIgnoreCase));
        return query.OrderByDescending(x => x.TimestampUtc).Take(200).ToList();
    }

    public IReadOnlyList<SloStatus> EvaluateSlos()
    {
        var latest = _metrics
            .GroupBy(x => x.Name)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.TimestampUtc).First().Value, StringComparer.OrdinalIgnoreCase);

        return _slos.Select(slo =>
        {
            latest.TryGetValue(slo.MetricName, out var value);
            var ok = slo.Operator == ">" ? value >= slo.Target : value <= slo.Target;
            return new SloStatus(slo.Id, slo.Name, slo.MetricName, slo.Operator, slo.Target, value, ok ? "healthy" : "breach", ok ? "Within target" : "SLO breach detected");
        }).ToList();
    }

    public IReadOnlyList<AnomalyEvent> GetAnomalies(string? type = null)
    {
        var query = _anomalies.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(type)) query = query.Where(x => x.Type.Contains(type, StringComparison.OrdinalIgnoreCase));
        return query.OrderByDescending(x => x.TimestampUtc).Take(100).ToList();
    }

    public TraceSpan StartSpan(string pipeline, string operation, string tenantId = "default", string messageId = "synthetic")
    {
        var now = DateTimeOffset.UtcNow;
        var span = new TraceSpan(
            Id: Guid.NewGuid().ToString("N"),
            TraceId: Guid.NewGuid().ToString("N"),
            ParentId: null,
            MessageId: messageId,
            TenantId: tenantId,
            Region: "eu-west",
            NodeId: Environment.MachineName,
            Pipeline: pipeline,
            Operation: operation,
            StartUtc: now,
            DurationMs: Random.Shared.Next(12, 220),
            Status: "ok");
        Enqueue(_spans, span, 500);
        return span;
    }

    public void EmitMetric(string name, double value, string pipeline = "platform", string region = "eu-west")
    {
        Enqueue(_metrics, new MetricPoint(DateTimeOffset.UtcNow, name, value, "gauge", pipeline, region, Environment.MachineName), 1000);
        DetectAnomaly(name, value, pipeline, region);
    }

    public void WriteLog(string severity, string message, string pipeline = "platform", string tenantId = "default", string messageId = "-")
    {
        Enqueue(_logs, new LogEvent(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, severity, tenantId, messageId, pipeline, Environment.MachineName, "eu-west", message), 1000);
    }

    private string CalculateHealth()
    {
        var breaches = EvaluateSlos().Count(x => x.Status == "breach");
        return breaches == 0 ? "healthy" : breaches == 1 ? "warning" : "degraded";
    }

    private void DetectAnomaly(string name, double value, string pipeline, string region)
    {
        var shouldEmit = name switch
        {
            "delivery.p95.ms" when value > 2500 => true,
            "queue.depth" when value > 1000 => true,
            "api.p95.ms" when value > 500 => true,
            _ => false
        };

        if (!shouldEmit) return;
        Enqueue(_anomalies, new AnomalyEvent(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, name, pipeline, region, "warning", $"Metric {name} reached {value:0.##}", "Auto-throttle and inspect recent traces."), 200);
    }

    private void Seed()
    {
        var pipelines = new[] { "smtp", "queue", "policy", "dkim", "storage", "delivery", "webhook", "archive" };
        for (var i = 0; i < 18; i++)
        {
            var traceId = Guid.NewGuid().ToString("N");
            var messageId = $"msg-{10000 + i}";
            string? parent = null;
            var start = DateTimeOffset.UtcNow.AddMinutes(-i * 3);
            foreach (var pipeline in pipelines)
            {
                var id = Guid.NewGuid().ToString("N");
                Enqueue(_spans, new TraceSpan(id, traceId, parent, messageId, "tenant-main", i % 3 == 0 ? "us-east" : "eu-west", $"node-{i % 4 + 1}", pipeline, $"{pipeline}.process", start.AddMilliseconds(i * 10), 20 + i * 7, "ok"), 500);
                parent = id;
            }
        }

        var metricNames = new[] { "delivery.p95.ms", "queue.lag.ms", "api.p95.ms", "platform.uptime.percent", "smtp.sessions.sec", "bounce.rate", "complaint.rate", "webhook.latency.ms" };
        foreach (var name in metricNames)
        {
            for (var i = 0; i < 12; i++)
            {
                var value = name switch
                {
                    "platform.uptime.percent" => 99.995,
                    "delivery.p95.ms" => 500 + i * 30,
                    "queue.lag.ms" => 120 + i * 18,
                    "api.p95.ms" => 110 + i * 6,
                    "smtp.sessions.sec" => 10 + i,
                    "bounce.rate" => 0.8 + i * 0.03,
                    "complaint.rate" => 0.04 + i * 0.01,
                    _ => 80 + i * 4
                };
                Enqueue(_metrics, new MetricPoint(DateTimeOffset.UtcNow.AddMinutes(-i), name, value, "gauge", name.Split('.')[0], i % 2 == 0 ? "eu-west" : "us-east", $"node-{i % 3 + 1}"), 1000);
            }
        }

        WriteLog("Info", "SMTP session accepted and correlated with queue pipeline.", "smtp", "tenant-main", "msg-10001");
        WriteLog("Warning", "Delivery retry latency crossed soft threshold for recipient domain.", "delivery", "tenant-main", "msg-10004");
        WriteLog("Info", "Archive commit completed with hash-chain seal.", "archive", "tenant-main", "msg-10009");
        Enqueue(_anomalies, new AnomalyEvent(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow.AddMinutes(-4), "bounce-spike", "delivery", "eu-west", "warning", "Bounce rate increased above baseline for 10 minutes.", "Slow tenant route and inspect reputation graph."), 200);
    }

    private void Enqueue<T>(ConcurrentQueue<T> queue, T value, int max)
    {
        lock (_sync)
        {
            queue.Enqueue(value);
            while (queue.Count > max && queue.TryDequeue(out _)) { }
        }
    }
}

public sealed record TelemetrySnapshot(DateTimeOffset StartedUtc, string CorrelationId, string Health, IReadOnlyList<TraceSpan> Spans, IReadOnlyList<MetricPoint> Metrics, IReadOnlyList<LogEvent> Logs, IReadOnlyList<SloStatus> Slos, IReadOnlyList<AnomalyEvent> Anomalies);
public sealed record TraceSpan(string Id, string TraceId, string? ParentId, string MessageId, string TenantId, string Region, string NodeId, string Pipeline, string Operation, DateTimeOffset StartUtc, double DurationMs, string Status);
public sealed record MetricPoint(DateTimeOffset TimestampUtc, string Name, double Value, string Unit, string Pipeline, string Region, string NodeId);
public sealed record LogEvent(string Id, DateTimeOffset TimestampUtc, string Severity, string TenantId, string MessageId, string Pipeline, string NodeId, string Region, string Message);
public sealed record SloDefinition(string Id, string Name, string MetricName, string Operator, double Target, string DefaultStatus);
public sealed record SloStatus(string Id, string Name, string MetricName, string Operator, double Target, double Current, string Status, string Notes);
public sealed record AnomalyEvent(string Id, DateTimeOffset TimestampUtc, string Type, string Pipeline, string Region, string Severity, string Summary, string RecommendedAction);

internal static class TelemetryQueueExtensions
{
    public static IEnumerable<T> TakeLastSafe<T>(this ConcurrentQueue<T> queue, int count)
    {
        var snapshot = queue.ToArray();
        return snapshot.Skip(Math.Max(0, snapshot.Length - count));
    }
}
