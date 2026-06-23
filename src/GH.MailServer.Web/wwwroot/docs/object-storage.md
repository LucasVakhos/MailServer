# GH.MailServer Object Storage API

Use API keys with `stats.read` for read endpoints and `storage.write` for write endpoints.

## Put object

```http
POST /api/storage/object
Authorization: Bearer <api-key>
Content-Type: application/json

{
  "tenant": "default",
  "fileName": "message.eml",
  "contentType": "message/rfc822",
  "base64": "SGVsbG8=",
  "tier": "Hot",
  "compression": "GZip",
  "encrypt": true
}
```

## Move tier

```http
POST /api/storage/tier/{id}
{
  "tier": "Cold"
}
```

## Restore

```http
POST /api/storage/restore/{id}
{
  "targetTier": "Hot"
}
```
