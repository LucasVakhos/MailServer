# GH.MailServer — Webhooks + Event Bus

Добавлен production-layer для событий почтового сервера.

## Event Bus

События пишутся в:

```text
mailstore/events.json
```

Хранится до 1000 последних событий.

## Webhook delivery log

Доставки webhook пишутся в:

```text
mailstore/webhook-deliveries.json
```

Для каждого вызова сохраняются:

- event id
- subscription id
- event name
- url
- attempt
- status code
- success
- message
- started / finished UTC

## Подпись

Если указан secret, отправляется заголовок:

```text
X-GH-Mail-Signature: sha256=<hmac-sha256>
```

Дополнительные заголовки:

```text
X-GH-Mail-Event
X-GH-Mail-Event-Id
X-GH-Mail-Delivery
```

## API

```http
GET    /api/events
POST   /api/events/publish
GET    /api/webhooks
POST   /api/webhooks
DELETE /api/webhooks/{id}
POST   /api/webhooks/test
GET    /api/webhooks/deliveries
```

## UI

Новая страница:

```text
/webhooks
```

В ней доступны:

- список подписок
- добавление webhook
- тестовая доставка
- последние события Event Bus
- последние webhook deliveries

## Подключённые события

- `queue.enqueued`
- `message.incoming.saved`
- `message.deleted`
- `message.read.changed`
- `message.star.changed`
- `message.moved`
- `contact.saved`
- `calendar.event.saved`
- `calendar.invite.sent`

Можно подписаться на конкретные события через запятую или на все через `*`.
