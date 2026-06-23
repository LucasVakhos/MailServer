# Phase 18 — HA Cluster / Geo Replication

Added a high-availability control layer for GH.MailServer.

## UI

- `/ha-cluster` — HA Cluster / Geo Replication dashboard.
- Sidebar navigation item: `HA / Geo`.

## Services

- `HighAvailabilityService`
  - cluster snapshot
  - node heartbeat
  - quorum status
  - leader detection
  - geo-replication links
  - mail shard placement
  - failover plan
  - simulated promotion event

## API

Tenant-scoped endpoints under `/api/ha`:

- `GET /api/ha/snapshot`
- `POST /api/ha/heartbeat`
- `GET /api/ha/failover/plan?failedNode=node-name`
- `POST /api/ha/failover/promote`

## Version

- `1.0.2.3560`

## Notes

The implementation is intentionally dependency-light and in-memory for the current phase, so it compiles into the existing Blazor/Web project without requiring new infrastructure. It is ready to be replaced by Redis/SQL/Consul/etcd backed state in the next phase.
