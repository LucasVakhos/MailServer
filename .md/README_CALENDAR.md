# GH.MailServer — Calendar + ICS MVP

Добавлено:

- Web page `/calendar`
- создание / редактирование / удаление событий
- участники события через контакты
- RRULE поле для повторов, например `FREQ=WEEKLY;BYDAY=MO`
- напоминание `VALARM`
- генерация `.ics`
- скачивание `.ics` через `/calendar/ics/{id}`
- отправка приглашения как HTML-письмо с `.ics` вложением в Sent
- импорт `.ics` вложений из Inbox
- автоматическое добавление участников в Contacts

Запуск:

```powershell
dotnet run --project .\src\GH.MailServer.Web\GH.MailServer.Web.csproj
```

Открой:

```text
/calendar
```

