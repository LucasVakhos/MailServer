# GH.MailServer Web MVP

Добавлен проект `GH.MailServer.Web` — первый Blazor Web UI поверх текущего файлового MailStore/Queue.

## Запуск SMTP/IMAP

```powershell
dotnet run --project .\src\GH.MailServer.Smtp\GH.MailServer.Smtp.csproj -- 2525
```

## Запуск WebMail

```powershell
dotnet run --project .\src\GH.MailServer.Web\GH.MailServer.Web.csproj
```

По умолчанию вход:

```text
admin / 123456
```

или любой пользователь из `users.json`.

## Что есть

- Login / Logout
- Inbox
- чтение письма
- Sent
- Trash
- Compose MVP
- Queue dashboard
- Campaign dashboard
- Settings

## Важно

Это первый Web MVP без внешних NuGet-пакетов, чтобы проект собирался сразу. Следующий шаг — подключить DevExpress Blazor и заменить таблицы/формы на `DxGrid`, `DxFormLayout`, `DxTreeView`, `DxPopup`.
