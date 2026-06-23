# Phase 17 — Mail Intelligence / Compliance Layer

Добавлено в `GH.MailServer.Web`:

- Compliance Layer: retention policies, legal hold, audit trail, journaling, GDPR export/delete dry-run.
- Mail Intelligence: spam probability, phishing probability, intent classifier, priority score, sentiment, summary, auto-tags.
- DLP Engine: credit cards, IBAN, API keys, private keys, password leaks.
- Archive Vault: WORM-style immutable objects, retention lock, SHA-256 hash chain, integrity report.
- Security Center: threat events, abuse pattern analysis, DLP/phishing event registration.
- Abuse Prevention: burst/snowshoe-style sending heuristics.

UI pages:

- `/security-center`
- `/compliance`
- `/archive-vault`
- `/intelligence`

Public API additions:

- `GET /v1/security/events`
- `GET /v1/security/dashboard`
- `POST /v1/security/phishing/check`
- `POST /v1/security/abuse/analyze`
- `GET /v1/compliance/audit`
- `GET /v1/compliance/retention`
- `POST /v1/compliance/retention`
- `POST /v1/compliance/legal-hold`
- `POST /v1/compliance/gdpr/export`
- `POST /v1/compliance/gdpr/delete`
- `POST /v1/archive/seal`
- `POST /v1/archive/search`
- `GET /v1/archive/integrity`
- `POST /v1/dlp/scan`
- `GET /v1/dlp/findings`
- `POST /v1/intelligence/analyze`

Version bumped to `1.0.2.3550`.
