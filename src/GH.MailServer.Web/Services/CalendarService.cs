using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace GH.MailServer.Web.Services;

public sealed class CalendarService(IOptions<WebMailOptions> options, MailStoreWebService mail, ContactBookService contacts)
{
    private readonly WebMailOptions _options = options.Value;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public IReadOnlyList<CalendarEventRow> List(string email)
    {
        var path = GetFile(email);
        if (!File.Exists(path)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<CalendarEventRow>>(File.ReadAllText(path, Encoding.UTF8), JsonOptions) ?? [];
        }
        catch { return []; }
    }

    public CalendarEventRow? Get(string email, string id) => List(email).FirstOrDefault(x => x.Id == id);

    public CalendarEventRow Save(string ownerEmail, CalendarEventEdit edit)
    {
        var items = List(ownerEmail).ToList();
        var id = string.IsNullOrWhiteSpace(edit.Id) ? Guid.NewGuid().ToString("N") : edit.Id;
        var attendees = SplitEmails(edit.Attendees).ToArray();
        var row = new CalendarEventRow(
            id,
            string.IsNullOrWhiteSpace(edit.Title) ? "Без названия" : edit.Title.Trim(),
            edit.Description?.Trim() ?? "",
            edit.Location?.Trim() ?? "",
            edit.StartLocal,
            edit.EndLocal <= edit.StartLocal ? edit.StartLocal.AddHours(1) : edit.EndLocal,
            attendees,
            edit.RRule?.Trim() ?? "",
            edit.ReminderMinutes,
            DateTimeOffset.UtcNow);

        var idx = items.FindIndex(x => x.Id == id);
        if (idx >= 0) items[idx] = row; else items.Add(row);
        SaveAll(ownerEmail, items.OrderBy(x => x.StartLocal).ToList());

        foreach (var attendee in attendees)
        {
            var name = attendee.Split('@')[0];
            if (!contacts.List(ownerEmail).Any(c => c.Email.Equals(attendee, StringComparison.OrdinalIgnoreCase)))
            {
                contacts.Save(ownerEmail, new ContactEditModel { Name = name, Email = attendee, Group = "Calendar", Tags = "calendar", Notes = "Автоматически добавлен из приглашения календаря" });
            }
        }

        return row;
    }

    public bool Delete(string email, string id)
    {
        var items = List(email).ToList();
        var removed = items.RemoveAll(x => x.Id == id) > 0;
        if (removed) SaveAll(email, items);
        return removed;
    }

    public string SendInvite(string ownerEmail, CalendarEventRow ev)
    {
        if (ev.Attendees.Count == 0) return "Нет участников для отправки.";
        var ics = BuildIcs(ownerEmail, ev, "REQUEST");
        var body = $"""
            <h2>{Html(ev.Title)}</h2>
            <p><b>Когда:</b> {ev.StartLocal:g} - {ev.EndLocal:g}</p>
            <p><b>Где:</b> {Html(ev.Location)}</p>
            <p>{Html(ev.Description).Replace("\n", "<br />")}</p>
            <p>Во вложении календарное приглашение .ics.</p>
            """;
        var attachment = new ComposeAttachment($"invite-{ev.Id}.ics", "text/calendar; method=REQUEST; charset=utf-8", Encoding.UTF8.GetBytes(ics));
        var path = mail.SaveSent(ownerEmail, string.Join(",", ev.Attendees), "Invitation: " + ev.Title, body, true, [attachment]);
        return "Приглашение сохранено в Sent: " + path;
    }

    public int ImportIcsFromInbox(string ownerEmail)
    {
        var imported = 0;
        var inbox = mail.List(ownerEmail, "Inbox");
        var known = List(ownerEmail).ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);

        foreach (var row in inbox)
        {
            var msg = mail.Read(ownerEmail, "Inbox", row.FileName);
            if (msg is null) continue;
            foreach (var att in msg.Attachments.Where(a => a.FileName.EndsWith(".ics", StringComparison.OrdinalIgnoreCase)))
            {
                using var stream = mail.OpenAttachment(ownerEmail, "Inbox", row.FileName, att.FileName);
                if (stream is null) continue;
                using var reader = new StreamReader(stream, Encoding.UTF8, true);
                var text = reader.ReadToEnd();
                var ev = ParseIcs(text);
                if (ev is null || known.ContainsKey(ev.Id)) continue;
                known[ev.Id] = ev;
                imported++;
            }
        }

        if (imported > 0) SaveAll(ownerEmail, known.Values.OrderBy(x => x.StartLocal).ToList());
        return imported;
    }

    public static string BuildIcs(string organizerEmail, CalendarEventRow ev, string method = "PUBLISH")
    {
        var sb = new StringBuilder();
        sb.AppendLine("BEGIN:VCALENDAR");
        sb.AppendLine("VERSION:2.0");
        sb.AppendLine("PRODID:-//GH MailServer//Calendar//RU");
        sb.AppendLine("CALSCALE:GREGORIAN");
        sb.AppendLine("METHOD:" + method);
        sb.AppendLine("BEGIN:VEVENT");
        sb.AppendLine("UID:" + ev.Id + "@gh.mailserver");
        sb.AppendLine("DTSTAMP:" + ToUtcStamp(DateTimeOffset.UtcNow));
        sb.AppendLine("DTSTART:" + ToUtcStamp(ev.StartLocal));
        sb.AppendLine("DTEND:" + ToUtcStamp(ev.EndLocal));
        sb.AppendLine("SUMMARY:" + EscapeIcs(ev.Title));
        if (!string.IsNullOrWhiteSpace(ev.Location)) sb.AppendLine("LOCATION:" + EscapeIcs(ev.Location));
        if (!string.IsNullOrWhiteSpace(ev.Description)) sb.AppendLine("DESCRIPTION:" + EscapeIcs(ev.Description));
        if (!string.IsNullOrWhiteSpace(ev.RRule)) sb.AppendLine("RRULE:" + ev.RRule);
        sb.AppendLine("ORGANIZER:mailto:" + organizerEmail);
        foreach (var attendee in ev.Attendees)
            sb.AppendLine("ATTENDEE;ROLE=REQ-PARTICIPANT;PARTSTAT=NEEDS-ACTION;RSVP=TRUE:mailto:" + attendee);
        if (ev.ReminderMinutes > 0)
        {
            sb.AppendLine("BEGIN:VALARM");
            sb.AppendLine("TRIGGER:-PT" + ev.ReminderMinutes + "M");
            sb.AppendLine("ACTION:DISPLAY");
            sb.AppendLine("DESCRIPTION:" + EscapeIcs(ev.Title));
            sb.AppendLine("END:VALARM");
        }
        sb.AppendLine("END:VEVENT");
        sb.AppendLine("END:VCALENDAR");
        return FoldIcs(sb.ToString());
    }

    private CalendarEventRow? ParseIcs(string text)
    {
        var lines = UnfoldIcs(text).Split('\n').Select(x => x.Trim('\r')).ToList();
        if (!lines.Any(x => x.Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))) return null;
        var uid = GetLine(lines, "UID") ?? Guid.NewGuid().ToString("N") + "@gh.mailserver";
        var id = uid.Split('@')[0];
        var title = UnescapeIcs(GetLine(lines, "SUMMARY") ?? "Imported event");
        var location = UnescapeIcs(GetLine(lines, "LOCATION") ?? "");
        var description = UnescapeIcs(GetLine(lines, "DESCRIPTION") ?? "");
        var start = ParseIcsDate(GetLine(lines, "DTSTART")) ?? DateTime.Now;
        var end = ParseIcsDate(GetLine(lines, "DTEND")) ?? start.AddHours(1);
        var attendees = lines.Where(x => x.StartsWith("ATTENDEE", StringComparison.OrdinalIgnoreCase))
            .Select(x => x[(x.LastIndexOf(':') + 1)..].Replace("mailto:", "", StringComparison.OrdinalIgnoreCase).Trim())
            .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var rrule = GetLine(lines, "RRULE") ?? "";
        return new CalendarEventRow(id, title, description, location, start, end, attendees, rrule, 0, DateTimeOffset.UtcNow);
    }

    private void SaveAll(string email, IReadOnlyList<CalendarEventRow> items)
    {
        var path = GetFile(email);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(items, JsonOptions), Encoding.UTF8);
    }

    private string GetFile(string email) => Path.Combine(Path.GetFullPath(_options.StorePath), SafeName(email), "calendar.json");
    private static string SafeName(string value) => new string(value.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch).ToArray()).Replace('@', '_');
    private static IEnumerable<string> SplitEmails(string value) => (value ?? "").Split(new[] { ',', ';', '\n', '\r', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(x => x.Contains('@')).Distinct(StringComparer.OrdinalIgnoreCase);
    private static string Html(string value) => System.Net.WebUtility.HtmlEncode(value ?? "");
    private static string ToUtcStamp(DateTimeOffset value) => value.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'");
    private static string EscapeIcs(string value) => (value ?? "").Replace("\\", "\\\\").Replace(";", "\\;").Replace(",", "\\,").Replace("\r\n", "\\n").Replace("\n", "\\n");
    private static string UnescapeIcs(string value) => (value ?? "").Replace("\\n", "\n").Replace("\\,", ",").Replace("\\;", ";").Replace("\\\\", "\\");
    private static string? GetLine(List<string> lines, string name)
    {
        var prefix = name + ":";
        foreach (var line in lines)
        {
            if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return line[prefix.Length..];
            if (line.StartsWith(name + ";", StringComparison.OrdinalIgnoreCase))
            {
                var idx = line.IndexOf(':');
                if (idx > 0) return line[(idx + 1)..];
            }
        }
        return null;
    }
    private static DateTime? ParseIcsDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim();
        string[] formats = value.EndsWith('Z') ? new[] { "yyyyMMdd'T'HHmmss'Z'" } : new[] { "yyyyMMdd'T'HHmmss", "yyyyMMdd" };
        if (DateTime.TryParseExact(value, formats, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var dt)) return dt.ToLocalTime();
        return DateTime.TryParse(value, out dt) ? dt : null;
    }
    private static string FoldIcs(string text)
    {
        var result = new StringBuilder();
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            while (Encoding.UTF8.GetByteCount(line) > 73)
            {
                var take = Math.Min(73, line.Length);
                result.AppendLine(line[..take]);
                line = " " + line[take..];
            }
            result.AppendLine(line);
        }
        return result.ToString().Replace("\n", "\r\n");
    }
    private static string UnfoldIcs(string text) => text.Replace("\r\n ", "").Replace("\n ", "");
}

public sealed record CalendarEventRow(string Id, string Title, string Description, string Location, DateTime StartLocal, DateTime EndLocal, IReadOnlyList<string> Attendees, string RRule, int ReminderMinutes, DateTimeOffset UpdatedUtc);
public sealed class CalendarEventEdit
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string Location { get; set; } = "";
    public DateTime StartLocal { get; set; } = DateTime.Now.Date.AddHours(10);
    public DateTime EndLocal { get; set; } = DateTime.Now.Date.AddHours(11);
    public string Attendees { get; set; } = "";
    public string RRule { get; set; } = "";
    public int ReminderMinutes { get; set; } = 15;
}
