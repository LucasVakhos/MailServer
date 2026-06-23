# GH.MailServer

SMTP/IMAP mail server prototype in C#/.NET.

## Run

```powershell
dotnet run --project .\src\GH.MailServer.Smtp\GH.MailServer.Smtp.csproj -- 2525
```

SMTP: `2525`  
IMAP: `1143`

## Console commands

```text
users
campaign sample
campaign send sample
queue
dkim init local.test
dkim dns local.test
spf check 1.2.3.4 sender@example.com mail.example.com
dmarc dns local.test
bounce scan
quit
```

## Added in this build

- SPF TXT resolver and SPF check command.
- Incoming SPF check for unauthenticated external senders.
- DMARC DNS TXT record generator.
- Bounce report generator for failed queue items.
- DKIM signing remains enabled when a private key exists.

