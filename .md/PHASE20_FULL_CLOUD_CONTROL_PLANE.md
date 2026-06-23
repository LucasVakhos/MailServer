# Phase 20 — Full Cloud Control Plane

Added a cloud control-plane layer for GH.MailServer.

## New service

- `Services/Cloud/CloudControlPlaneService.cs`
- Multi-region fabric: `eu-west`, `us-east`, `asia-sg`, `cold-dr`
- Region health and latency snapshot
- Auto-scaling targets for SMTP, Queue, API, Storage and Relay workers
- Tenant plans: Free, Pro, Business, Enterprise
- Usage metering and billing lines
- Tenant provisioning jobs
- Disaster recovery plan and failover promotion

## New UI pages

- `/cloud`
- `/billing`
- `/regions`
- `/scaling`
- `/provisioning`
- `/dr`

## New API endpoints

- `GET /api/cloud/status`
- `GET /api/cloud/regions`
- `GET /api/cloud/billing`
- `POST /api/cloud/provision`
- `POST /api/cloud/scale`
- `POST /api/cloud/failover`

## Version

`1.0.2.3580`

## Notes

This phase is intentionally local/in-memory and provider-ready. It gives the project compile-safe contracts, UI and API surfaces for real Kubernetes/cloud integrations later.
