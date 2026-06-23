# GH.MailServer Security & Compliance Layer

Phase 13 adds a lightweight enterprise security control-plane that is file-backed and safe to run in development without external services.

## Added services

- `SecurityComplianceService`
- Tenant-aware storage under `mailstore/security-compliance/{tenant}`
- DLP rules and scan results
- Attachment risk scanner
- Quarantine store
- Audit trail
- Compliance journal
- Legal hold register
- Tenant encryption key with rotation
- Zero-trust risk evaluation

## API endpoints

### Overview

```http
GET /api/security/overview?tenantId=default
```

### DLP

```http
GET  /api/security/dlp/rules?tenantId=default
POST /api/security/dlp/rules?tenantId=default
POST /api/security/dlp/scan
```

Default rules detect:

- credit cards
- IBAN
- API keys / tokens / passwords
- passport-like values
- private keys

### Attachments

```http
POST /api/security/attachments/scan
```

Detects:

- executable/script extensions
- double extensions
- archives requiring sandbox review

### Encryption

```http
POST /api/security/crypto/encrypt
POST /api/security/crypto/decrypt
POST /api/security/crypto/rotate-key?tenantId=default
```

The current implementation is a local tenant envelope encryption layer named `GH-PGP-LITE`.
It is intended as the project integration layer. Real OpenPGP/S/MIME providers can be swapped in later without changing API shape.

### Quarantine

```http
GET  /api/security/quarantine?tenantId=default
POST /api/security/quarantine/{id}/release?tenantId=default
```

### Audit

```http
GET /api/security/audit?tenantId=default&take=200
```

### Compliance journal

```http
POST /api/security/journal
GET  /api/security/journal?tenantId=default
```

### Legal hold

```http
GET    /api/security/legalhold?tenantId=default
POST   /api/security/legalhold
DELETE /api/security/legalhold/{messageId}?tenantId=default
```

### Zero trust

```http
POST /api/security/zero-trust/evaluate
```

Signals:

- IP presence
- country
- device id
- session age
- admin action

Decision:

- `allow`
- `challenge`
- `deny`

## Build note

Version bumped to `1.0.2.3529`.
