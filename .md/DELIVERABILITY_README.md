# GH.MailServer Deliverability

Добавлен слой проверки доставляемости писем.

## UI

Раздел доступен в меню:

- `Администрирование -> Deliverability`
- URL: `/deliverability`

## Что проверяется

- SPF по заголовку `Authentication-Results`
- DKIM по заголовку `Authentication-Results`
- DMARC по заголовку `Authentication-Results`
- Bayesian spam-score
- Sender reputation
- Итоговый deliverability score 0..100
- Рекомендации по исправлению

## API

### Проверка письма

`POST /api/deliverability/check`

Требуемый scope API key: `stats.read`

```json
{
  "from": "sender@example.com",
  "subject": "Hello",
  "body": "Test message",
  "rawHeaders": "Authentication-Results: mx.local; spf=pass; dkim=pass; dmarc=pass"
}
```

### DNS подсказки

`GET /api/deliverability/dns?domain=example.com&selector=mail`

Требуемый scope API key: `stats.read`

Возвращает шаблоны SPF, DKIM и DMARC TXT-записей.

## Важно

На этом этапе TXT DNS-записи не запрашиваются напрямую. Сервис анализирует уже полученные SMTP/MTA заголовки `Authentication-Results`, что безопаснее и не добавляет внешних зависимостей.
