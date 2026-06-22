# GH.MailServer — Sieve Engine layer

Добавлено:

- Sieve-like rules per mailbox: `mailstore/sieve/<email>.json`
- routing by `from`, `to`, `subject`, `body`, or `header:<Name>`
- built-in spam folder rule by `X-GH-Spam-Score`, `X-Spam-Score`, or `Authentication-Results: dmarc=fail`
- Vacation AutoResponder queue: `mailstore/autoresponder-queue/*.eml`
- UI page: `/sieve`
- CLI helper: `sieve sample <email>`

Пример:

```powershell
dotnet run --project .\src\GH.MailServer.Smtp\GH.MailServer.Smtp.csproj
sieve sample admin@local.test
```

После этого можно открыть `/sieve` в Web UI и править правила.
