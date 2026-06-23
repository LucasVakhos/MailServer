# GH.MailServer — REST API + Webhooks

Добавлен слой API для интеграции внешних приложений с почтовым сервером.

## Стартовый ключ

При первом запуске Web-проекта будет создан файл:

```text
mailstore/api-keys.json
```

Стартовый dev-ключ:

```text
dev-local-key
```

Передавать можно так:

```http
X-Api-Key: dev-local-key
```

или так:

```http
Authorization: Bearer dev-local-key
```

## Health

```http
GET /api/health
```

## Отправка письма

```http
POST /api/send
X-Api-Key: dev-local-key
Content-Type: application/json
```

```json
{
  "from": "admin@local.test",
  "to": "test@local.test",
  "subject": "Hello API",
  "body": "<b>Привет из API</b>",
  "isHtml": true,
  "attachments": []
}
```

Вложения передаются base64:

```json
{
  "fileName": "readme.txt",
  "contentType": "text/plain",
  "base64": "0J/RgNC40LLQtdGCIQ=="
}
```

## Сообщения

```http
GET /api/messages?email=admin@local.test&mailbox=Inbox
GET /api/message/Inbox/FILE.eml?email=admin@local.test
DELETE /api/message/Inbox/FILE.eml?email=admin@local.test
```

## Очередь

```http
GET /api/queue
GET /api/queue?folder=failed
GET /api/stats
```

## Контакты

```http
GET /api/contacts?email=admin@local.test
POST /api/contacts?email=admin@local.test
```

```json
{
  "name": "Ivan",
  "email": "ivan@example.com",
  "group": "Clients",
  "tags": "vip,client",
  "notes": "Important contact"
}
```

## Календарь

```http
GET /api/calendar?email=admin@local.test
POST /api/calendar?email=admin@local.test
POST /api/calendar/{id}/invite?email=admin@local.test
```

## Webhooks

События:

```text
message.sent
message.deleted
contact.saved
calendar.event.saved
calendar.invite.sent
```

Добавить webhook:

```http
POST /api/webhooks
X-Api-Key: dev-local-key
Content-Type: application/json
```

```json
{
  "url": "https://example.com/webhook",
  "events": "message.sent contact.saved",
  "secret": "optional-secret"
}
```

Список:

```http
GET /api/webhooks
```

Удалить:

```http
DELETE /api/webhooks/{id}
```

## API keys

```http
GET /api/api-keys
POST /api/api-keys
```

Создать ключ:

```json
{
  "name": "CRM integration",
  "scopes": "mail.send contacts.read contacts.write",
  "rateLimitPerMinute": 120
}
```

## Scopes

```text
mail.send
mail.read
mail.write
contacts.read
contacts.write
calendar.read
calendar.write
queue.read
bounces.read
stats.read
webhooks.write
admin
```
