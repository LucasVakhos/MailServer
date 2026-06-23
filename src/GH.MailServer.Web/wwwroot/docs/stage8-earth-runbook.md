# GH.MailServer Return-to-Earth Runbook

## Goal
Bring the cosmic architecture back to a practical deployment baseline.

## Checklist
1. Build images from `deploy/docker`.
2. Start local cluster with `deploy/docker-compose.cluster.yml`.
3. Create Kubernetes namespace from `deploy/k8s/namespace.yaml`.
4. Deploy Web and SMTP workloads.
5. Configure persistent mailbox/queue volumes.
6. Move API keys, JWT secrets and DKIM keys to Kubernetes secrets.
7. Validate DNS: MX, SPF, DKIM and DMARC.
8. Enable observability dashboards.
9. Run SMTP/IMAP smoke tests.
10. Only then expose public ports.

## Safety
Do not publish outbound SMTP before SPF/DKIM/DMARC and abuse controls are verified.
