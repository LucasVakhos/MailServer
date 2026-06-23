# Phase 21 — Observability / Telemetry Mesh

Version: `1.0.2.3590`

## Added

- `Services/Telemetry/TelemetryService.cs`
- Distributed trace model: `TraceSpan`
- Metrics model: `MetricPoint`
- Structured logs: `LogEvent`
- SLO/SLA model: `SloDefinition`, `SloStatus`
- Anomaly model: `AnomalyEvent`

## UI routes

- `/telemetry`
- `/traces`
- `/metrics`
- `/log-stream`
- `/slo`
- `/anomalies`

## API routes

- `GET /api/telemetry/snapshot`
- `GET /api/telemetry/metrics`
- `GET /api/telemetry/traces`
- `GET /api/telemetry/logs`
- `GET /api/telemetry/slo`
- `GET /api/telemetry/anomalies`

## Scope

The phase adds an in-memory telemetry mesh suitable for the current prototype architecture:

- SMTP / queue / policy / DKIM / storage / delivery / webhook / archive traces
- live metrics for queue depth, latency, throughput and health
- structured log stream with tenant/message/pipeline correlation
- SLO evaluation
- anomaly detection hooks

This is ready to be wired later to OpenTelemetry exporters, Prometheus, Grafana, Loki or Seq.
