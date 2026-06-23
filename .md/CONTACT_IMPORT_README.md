# GH.MailServer — Contacts Import

Контакты теперь импортируются не только из Inbox, но и из всей локальной почты пользователя, а также из файлов разных источников.

## Поддерживаемые форматы

- Google Contacts CSV
- Outlook CSV
- Thunderbird / общий CSV или TXT с разделителями `,`, `;`, TAB
- vCard: `.vcf`, `.vcard`
- JSON: простые массивы объектов, Google Takeout-подобные структуры `names[]`, `emailAddresses[]`
- XML: generic contact XML, атрибуты и дочерние элементы
- LDAP / LDIF: `.ldif`, поля `mail`, `cn`, `displayName`, `telephoneNumber`, `o`, `ou`

## Web UI

Страница `/contacts`:

- `Импорт из Inbox` — берёт адреса отправителей и получателей из входящих писем.
- `Импорт из всей почты` — проходит по всем папкам пользователя.
- Файловый импорт — принимает `.csv`, `.txt`, `.vcf`, `.vcard`, `.json`, `.xml`, `.ldif`.

## Merge-логика

Контакт определяется по email без учёта регистра.

Если email уже есть:

- группы объединяются;
- теги объединяются;
- заметки дописываются без дублей;
- имя обновляется только если старое имя было пустым или автогенерированным из email.

## Важные файлы

- `src/GH.MailServer.Web/Services/Contacts/ContactImportService.cs`
- `src/GH.MailServer.Web/Services/ContactBookService.cs`
- `src/GH.MailServer.Web/Components/Pages/Contacts.razor`
