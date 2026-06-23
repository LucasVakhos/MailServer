# GH.MailServer Tracking Engine

Добавлен слой email telemetry.

## Endpoints

- `GET /track/open/{messageId}.png` — tracking pixel.
- `GET /track/click/{trackingId}` — click redirect with logging.
- `GET /api/analytics/dashboard` — queue + tracking dashboard.
- `GET /api/analytics/message/{messageId}` — message metrics.
- `GET /api/analytics/timeline/{messageId}` — message timeline.
- `POST /api/tracking/rewrite` — rewrites HTML links and appends open pixel.

## Events

- `mail.opened`
- `mail.clicked`

События уходят в EventBus/Webhooks. Версия: `1.0.2.3527`.
