# GH.MailServer Phase 9 — Tenant / Domains / API Keys

Added in GH.MailServer(55).

## Tenants

- `GET /api/tenants`
- `GET /api/tenants/{tenantId}`
- `POST /api/tenants`
- `DELETE /api/tenants/{tenantId}`

## Tenant domains

- `POST /api/tenants/{tenantId}/domains`
- `POST /api/tenants/{tenantId}/domains/{domain}/verify`
- `GET /api/tenants/{tenantId}/domains/{domain}/dns`

DNS helper returns MX, SPF, DKIM, DMARC and verification TXT records.

## Tenant API keys

- `GET /api/tenants/{tenantId}/api-keys`
- `POST /api/tenants/{tenantId}/api-keys`
- `DELETE /api/tenants/{tenantId}/api-keys/{keyId}`

Scopes are stored per tenant key. Suggested scopes:

- `mail.send`
- `mail.bulk`
- `campaign.manage`
- `contacts.read`
- `contacts.write`
- `analytics.read`
- `webhooks.manage`

## Tenant analytics

- `GET /api/tenants/{tenantId}/analytics`

Current snapshot includes tenant domains, users, keys and quota values.

## Storage

All tenant metadata is stored in:

```text
{StorePath}/tenants.json
```
