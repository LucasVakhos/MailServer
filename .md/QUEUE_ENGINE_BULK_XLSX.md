# Queue Engine + Bulk XLSX Send

## Queue Engine

Добавлен production-layer для outbound очереди:

- `pending` — ожидает отправки
- `processing` — взято воркером
- `retrying` — повторная попытка по расписанию
- `sent` — успешно отправлено
- `bounced` — bounce-кандидаты
- `deadletter` — окончательно не доставлено

Retry policy:

```text
1m, 5m, 15m, 30m, 1h, 6h, 24h
```

Replay endpoint:

```http
POST /api/queue/{folder}/{file}/replay
```

## Bulk XLSX endpoint

Endpoint для массовой постановки писем в очередь:

```http
POST /api/send/bulk-xlsx
```

Scope API key: `mail.send`.

### JSON body

```json
{
  "from": "sender@example.com",
  "subject": "Привет, ##NAME##!",
  "plainTemplate": "Здравствуйте, ##NAME##!",
  "htmlTemplate": "<h1>Здравствуйте, ##NAME##!</h1>",
  "recipientsXlsxBase64": "...",
  "attachments": [
    {
      "fileName": "report.xlsx",
      "contentType": "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
      "base64": "..."
    }
  ]
}
```

XLSX recipients file: первый лист, первая строка — заголовки. Поддерживаются колонки:

- `Email` / `Mail` / `To` / `Recipient` / `Почта`
- `Name` / `Full Name` / `Display Name` / `ФИО` / `Имя`

Подстановки:

- `##NAME##`
- `##EMAIL##`
- любая колонка XLSX как `##COLUMN##`

Если указан `htmlTemplate`, письмо отправляется как HTML. Если HTML пустой, используется `plainTemplate`.
