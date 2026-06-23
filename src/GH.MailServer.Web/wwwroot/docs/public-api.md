# GH.MailServer Public API v1

Base URL: `/v1`

Authentication:

```http
Authorization: Bearer <api-key>
```

Tenant API keys are scoped and rate-limited. Supported public scopes include `mail.send`, `mail.read`, `analytics.read`, `events.read`, `campaigns.write`, and `webhooks.write`.

## Send

```http
POST /v1/send
Content-Type: application/json
Authorization: Bearer ght_xxx
```

```json
{
  "from": "noreply@example.com",
  "to": "user@example.net",
  "subject": "Hello",
  "text": "Plain text body",
  "html": "<b>HTML body</b>",
  "trackOpens": true,
  "trackClicks": true,
  "sandboxMode": "deliver"
}
```

Sandbox modes:

- `deliver` — enqueue real delivery.
- `accept` — accept request but do not enqueue delivery.
- `simulate` — return a simulated response.
- `do-not-deliver` — suppress delivery intentionally.

## Bulk send

```http
POST /v1/send/bulk
```

```json
{
  "sandboxMode": "accept",
  "messages": [
    { "from": "noreply@example.com", "to": "a@example.net", "subject": "A", "text": "Hello A" },
    { "from": "noreply@example.com", "to": "b@example.net", "subject": "B", "text": "Hello B" }
  ]
}
```

## Campaigns

```http
POST /v1/campaigns
```

```json
{
  "name": "June Promo",
  "subject": "Summer update",
  "from": "news@example.com",
  "tags": ["promo", "june"]
}
```

## Status, events, analytics

```http
GET /v1/messages/{id}
GET /v1/events?take=100
GET /v1/analytics
```

## SDK stubs

```http
GET /v1/sdk/csharp
GET /v1/sdk/typescript
GET /v1/sdk/python
GET /v1/sdk/php
```

Swagger UI is available at `/api-docs`.


## Deliverability Engine endpoints

Phase 16 adds deliverability control endpoints under `/api/deliverability`:

- `GET /api/deliverability/dashboard`
- `POST /api/deliverability/auth-check`
- `POST /api/deliverability/bounce/classify`
- `POST /api/deliverability/retry/decide`
- `POST /api/deliverability/warmup/{domain}`
- `GET /api/deliverability/warmup/{domain}`
- `POST /api/deliverability/suppress`
- `GET /api/deliverability/suppressions`
- `POST /api/deliverability/fbl`

Swagger UI: `/api-docs`.
