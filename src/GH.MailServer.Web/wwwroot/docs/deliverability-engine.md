# GH.MailServer Deliverability Engine — Phase 16

## Core modules

- SPF validation: `v=spf1`, `ip4`, `ip6`, `a`, `include`, `all` qualifiers.
- DKIM signer/verifier: relaxed canonicalization, RSA SHA-256 signing helper, body hash verification.
- DMARC evaluator: SPF/DKIM alignment and policy result (`none`, `quarantine`, `reject`).
- Bounce classifier: hard, soft, transient, policy, spam, mailbox full, greylisted.
- Adaptive retry matrix: SMTP 421/450/451/452 retry, 550/554 suppression/dead-letter logic.
- Reputation snapshot: domain/IP/tenant/campaign-ready score model.
- Warm-up engine: day-by-day domain/IP pool sending limits.
- Smart throttling: per-domain concurrency and per-minute limits by reputation.
- Suppression vault: bounced, complained, unsubscribed, invalid, manual blocked.
- Feedback loop ingestion: provider complaints with automatic suppression.

## API endpoints

```http
GET  /api/deliverability/dashboard
POST /api/deliverability/auth-check
POST /api/deliverability/bounce/classify
POST /api/deliverability/retry/decide
POST /api/deliverability/warmup/{domain}
GET  /api/deliverability/warmup/{domain}
POST /api/deliverability/suppress
GET  /api/deliverability/suppressions?domain=example.com
POST /api/deliverability/fbl
```

All endpoints use the existing API key pipeline.

## UI

Open:

```text
/deliverability
```

The page contains message inspection, authentication report, bounce intelligence, warm-up schedule and audit feed.
