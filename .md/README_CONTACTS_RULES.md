# GH.MailServer — Contacts + Rules Engine

Добавлено:

- Contacts: адресная книга, группы, теги, заметки, импорт адресов из Inbox.
- Compose: поле To теперь использует datalist из Contacts.
- Rules Engine: правила по From/To/Subject/Body/Any.
- Actions: MoveTo, Delete, MarkSpam.
- Apply Inbox: ручное применение правил к текущему Inbox.
- MailStore: Move(), ListFolders(), SaveDraft() заготовка для следующего этапа.

Запуск Web:

```powershell
dotnet run --project .\src\GH.MailServer.Web\GH.MailServer.Web.csproj
```

Новые страницы:

- /contacts
- /rules
