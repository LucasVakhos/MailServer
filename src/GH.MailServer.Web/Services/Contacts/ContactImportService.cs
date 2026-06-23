using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace GH.MailServer.Web.Services;

public sealed class ContactImportService(ContactBookService contactBook)
{
    public async Task<ContactImportResult> ImportAsync(string ownerEmail, string fileName, Stream stream, string defaultGroup, CancellationToken ct = default)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        var content = await reader.ReadToEndAsync(ct);
        var contacts = Parse(fileName, content);
        return contactBook.ImportContacts(ownerEmail, contacts, string.IsNullOrWhiteSpace(defaultGroup) ? "Imported" : defaultGroup.Trim());
    }

    public IReadOnlyList<ImportedContact> Parse(string fileName, string content)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (ext is ".vcf" or ".vcard" || content.Contains("BEGIN:VCARD", StringComparison.OrdinalIgnoreCase))
            return ParseVCard(content);

        if (ext is ".ldif" || LooksLikeLdif(content))
            return ParseLdif(content);

        if (ext is ".xml" || LooksLikeXml(content))
            return ParseXml(content);

        if (ext is ".json" || LooksLikeJson(content))
            return ParseJson(content);

        return ParseCsv(content);
    }

    private static IReadOnlyList<ImportedContact> ParseCsv(string content)
    {
        var rows = ReadDelimitedRows(content).Where(x => x.Count > 0 && x.Any(v => !string.IsNullOrWhiteSpace(v))).ToList();
        if (rows.Count == 0) return [];

        var header = rows[0].Select(NormalizeHeader).ToList();
        var hasHeader = header.Any(x => x.Contains("email") || x.Contains("mail") || x.Contains("почта") || x.Contains("имя") || x.Contains("name"));
        var dataRows = hasHeader ? rows.Skip(1) : rows;
        var result = new List<ImportedContact>();

        foreach (var row in dataRows)
        {
            string Get(params string[] keys)
            {
                if (hasHeader)
                {
                    for (var i = 0; i < header.Count && i < row.Count; i++)
                    {
                        if (keys.Any(k => header[i].Contains(k, StringComparison.OrdinalIgnoreCase)))
                            return row[i].Trim();
                    }
                }

                return string.Empty;
            }

            var emails = new[]
                {
                    Get("e mail 1 value", "e-mail 1 value", "primary email", "email address", "e-mail address", "e-mail", "email", "почта"),
                    Get("e mail 2 value", "e-mail 2 value", "secondary email", "alternate email"),
                    Get("e mail 3 value", "e-mail 3 value", "other email"),
                    hasHeader ? string.Empty : row.FirstOrDefault(x => x.Contains('@')) ?? string.Empty
                }
                .SelectMany(SplitEmails)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var given = Get("given name", "first name", "имя");
            var middle = Get("middle name", "second name", "отчество");
            var family = Get("family name", "last name", "surname", "фамилия");
            var display = Get("display name", "full name", "name", "nickname", "имя");
            var name = FirstNonEmpty(display, string.Join(' ', new[] { given, middle, family }.Where(x => !string.IsNullOrWhiteSpace(x))), hasHeader ? string.Empty : (row.Count > 0 ? row[0] : string.Empty));

            var company = Get("organization", "organisation", "company", "org", "компания", "организация");
            var department = Get("department", "отдел");
            var title = Get("job title", "title", "position", "должность");
            var group = FirstNonEmpty(Get("group membership", "categories", "category", "group", "labels", "folder", "группа"), company, "Imported");
            var notes = Get("notes", "note", "memo", "заметки", "description");
            var phone = FirstNonEmpty(Get("phone", "mobile", "mobile phone", "home phone", "business phone", "telephone", "телефон"));
            notes = AppendNote(notes, "Телефон", phone);
            notes = AppendNote(notes, "Компания", company);
            notes = AppendNote(notes, "Отдел", department);
            notes = AppendNote(notes, "Должность", title);

            foreach (var email in emails)
                result.Add(new ImportedContact(name, email, group, "csv, import", notes));
        }

        return result;
    }

    private static IReadOnlyList<ImportedContact> ParseVCard(string content)
    {
        var result = new List<ImportedContact>();
        var current = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLine in UnfoldVCardLines(content))
        {
            var line = rawLine.Trim();
            if (line.Equals("BEGIN:VCARD", StringComparison.OrdinalIgnoreCase))
            {
                current.Clear();
                continue;
            }

            if (line.Equals("END:VCARD", StringComparison.OrdinalIgnoreCase))
            {
                AddVCard(current, result);
                current.Clear();
                continue;
            }

            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var left = line[..colon];
            var key = left.Split(';')[0];
            var value = DecodeVCardValue(line[(colon + 1)..], left.Contains("QUOTED-PRINTABLE", StringComparison.OrdinalIgnoreCase));
            if (!current.TryGetValue(key, out var values))
            {
                values = [];
                current[key] = values;
            }
            values.Add(value);
        }

        AddVCard(current, result);
        return result;
    }

    private static void AddVCard(Dictionary<string, List<string>> card, List<ImportedContact> result)
    {
        if (card.Count == 0) return;
        var emails = card.TryGetValue("EMAIL", out var rawEmails) ? rawEmails.SelectMany(SplitEmails).Distinct(StringComparer.OrdinalIgnoreCase).ToList() : [];
        if (emails.Count == 0) return;

        var name = card.TryGetValue("FN", out var fn) ? fn.FirstOrDefault() ?? string.Empty : string.Empty;
        if (string.IsNullOrWhiteSpace(name) && card.TryGetValue("N", out var n))
            name = n.FirstOrDefault()?.Replace(';', ' ').Trim() ?? string.Empty;

        var group = card.TryGetValue("CATEGORIES", out var categories) ? string.Join(", ", categories.Where(x => !string.IsNullOrWhiteSpace(x))) : "Imported";
        var org = card.TryGetValue("ORG", out var orgs) ? orgs.FirstOrDefault() : null;
        var title = card.TryGetValue("TITLE", out var titles) ? titles.FirstOrDefault() : null;
        var phones = card.TryGetValue("TEL", out var tels) ? string.Join(", ", tels.Where(x => !string.IsNullOrWhiteSpace(x))) : string.Empty;
        var note = card.TryGetValue("NOTE", out var notes) ? notes.FirstOrDefault() ?? string.Empty : string.Empty;
        note = AppendNote(note, "ORG", org);
        note = AppendNote(note, "TITLE", title);
        note = AppendNote(note, "TEL", phones);

        foreach (var email in emails)
            result.Add(new ImportedContact(name, email, string.IsNullOrWhiteSpace(group) ? "Imported" : group, "vcard, import", note));
    }

    private static IReadOnlyList<ImportedContact> ParseLdif(string content)
    {
        var entries = content.Replace("\r\n", "\n").Replace('\r', '\n').Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        var result = new List<ImportedContact>();

        foreach (var entry in entries)
        {
            var values = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in entry.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                var colon = line.IndexOf(':');
                if (colon <= 0) continue;
                var key = NormalizeHeader(line[..colon]);
                var value = line[(colon + 1)..].Trim().TrimStart(':').Trim();
                if (!values.TryGetValue(key, out var list)) values[key] = list = [];
                list.Add(value);
            }

            string First(params string[] keys) => keys.Select(k => values.TryGetValue(NormalizeHeader(k), out var v) ? v.FirstOrDefault() ?? string.Empty : string.Empty).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? string.Empty;
            var emails = new[] { First("mail", "email", "rfc822Mailbox") }.SelectMany(SplitEmails).ToList();
            var name = First("cn", "displayName", "givenName", "sn", "uid");
            var group = First("o", "ou", "departmentNumber", "businessCategory");
            var notes = AppendNote(string.Empty, "Телефон", First("telephoneNumber", "mobile", "homePhone"));
            notes = AppendNote(notes, "Компания", First("company", "o"));
            foreach (var email in emails)
                result.Add(new ImportedContact(name, email, string.IsNullOrWhiteSpace(group) ? "LDAP" : group, "ldap, ldif, import", notes));
        }

        return result;
    }

    private static IReadOnlyList<ImportedContact> ParseXml(string content)
    {
        try
        {
            var doc = XDocument.Parse(content, LoadOptions.None);
            var result = new List<ImportedContact>();
            foreach (var element in doc.Descendants())
            {
                var attrs = element.Attributes().ToDictionary(x => NormalizeHeader(x.Name.LocalName), x => x.Value, StringComparer.OrdinalIgnoreCase);
                var children = element.Elements().GroupBy(x => NormalizeHeader(x.Name.LocalName)).ToDictionary(x => x.Key, x => x.Select(v => v.Value).ToList(), StringComparer.OrdinalIgnoreCase);
                string Get(params string[] names)
                {
                    foreach (var name in names.Select(NormalizeHeader))
                    {
                        if (attrs.TryGetValue(name, out var attr) && !string.IsNullOrWhiteSpace(attr)) return attr;
                        if (children.TryGetValue(name, out var child))
                        {
                            var value = child.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
                            if (!string.IsNullOrWhiteSpace(value)) return value;
                        }
                    }
                    return string.Empty;
                }

                var emails = new[] { Get("email", "mail", "emailAddress", "address") }.SelectMany(SplitEmails).ToList();
                if (emails.Count == 0) continue;
                var name = Get("displayName", "fullName", "name", "cn", "givenName");
                var group = FirstNonEmpty(Get("group", "category", "label", "company", "organization"), "XML");
                var notes = Get("notes", "note", "description");
                notes = AppendNote(notes, "Телефон", Get("phone", "telephone", "mobile"));
                foreach (var email in emails)
                    result.Add(new ImportedContact(name, email, group, "xml, import", notes));
            }
            return result.DistinctBy(x => x.Email, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch
        {
            return [];
        }
    }

    private static IReadOnlyList<ImportedContact> ParseJson(string content)
    {
        try
        {
            using var doc = JsonDocument.Parse(content);
            var result = new List<ImportedContact>();
            WalkJson(doc.RootElement, result);
            return result;
        }
        catch
        {
            return [];
        }
    }

    private static void WalkJson(JsonElement element, List<ImportedContact> result)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray()) WalkJson(item, result);
            return;
        }

        if (element.ValueKind != JsonValueKind.Object) return;

        var email = GetJsonString(element, "email", "mail", "emailAddress", "address", "primaryEmail");
        var name = GetJsonString(element, "name", "displayName", "fullName", "cn", "formattedName");
        var group = GetJsonString(element, "group", "category", "label", "company", "organization");
        var notes = GetJsonString(element, "notes", "note", "description", "biography");
        var phone = GetJsonString(element, "phone", "phoneNumber", "mobile", "telephone");

        if (string.IsNullOrWhiteSpace(email) && element.TryGetProperty("emailAddresses", out var emailAddresses) && emailAddresses.ValueKind == JsonValueKind.Array)
            email = string.Join(',', emailAddresses.EnumerateArray().Select(x => GetJsonString(x, "value", "email", "address")).Where(x => !string.IsNullOrWhiteSpace(x)));

        if (string.IsNullOrWhiteSpace(name) && element.TryGetProperty("names", out var names) && names.ValueKind == JsonValueKind.Array)
            name = names.EnumerateArray().Select(x => FirstNonEmpty(GetJsonString(x, "displayName", "formattedName", "givenName"), JoinJsonName(x))).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? string.Empty;

        notes = AppendNote(notes, "Телефон", phone);
        var emails = SplitEmails(email).ToList();
        if (emails.Count > 0)
        {
            foreach (var item in emails)
                result.Add(new ImportedContact(name, item, string.IsNullOrWhiteSpace(group) ? "Imported" : group, "json, import", notes));
        }
        else
        {
            foreach (var property in element.EnumerateObject()) WalkJson(property.Value, result);
        }
    }

    private static string JoinJsonName(JsonElement element) => string.Join(' ', new[] { GetJsonString(element, "givenName"), GetJsonString(element, "middleName"), GetJsonString(element, "familyName") }.Where(x => !string.IsNullOrWhiteSpace(x)));

    private static string GetJsonString(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object) return string.Empty;
        foreach (var name in names)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.String)
                    return property.Value.GetString() ?? string.Empty;
            }
        }
        return string.Empty;
    }

    private static List<List<string>> ReadDelimitedRows(string content)
    {
        var delimiter = DetectDelimiter(content);
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;

        for (var i = 0; i < content.Length; i++)
        {
            var ch = content[i];
            if (ch == '"')
            {
                if (quoted && i + 1 < content.Length && content[i + 1] == '"')
                {
                    field.Append('"');
                    i++;
                }
                else quoted = !quoted;
            }
            else if (ch == delimiter && !quoted)
            {
                row.Add(field.ToString());
                field.Clear();
            }
            else if ((ch == '\n' || ch == '\r') && !quoted)
            {
                if (ch == '\r' && i + 1 < content.Length && content[i + 1] == '\n') i++;
                row.Add(field.ToString());
                field.Clear();
                rows.Add(row);
                row = [];
            }
            else field.Append(ch);
        }

        row.Add(field.ToString());
        if (row.Any(x => !string.IsNullOrWhiteSpace(x))) rows.Add(row);
        return rows;
    }

    private static char DetectDelimiter(string content)
    {
        var firstLine = content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        var candidates = new[] { ',', ';', '\t' };
        return candidates.OrderByDescending(ch => firstLine.Count(x => x == ch)).First();
    }

    private static IEnumerable<string> UnfoldVCardLines(string content)
    {
        var lines = content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var current = new StringBuilder();
        foreach (var line in lines)
        {
            if (line.StartsWith(' ') || line.StartsWith('\t'))
                current.Append(line.TrimStart());
            else
            {
                if (current.Length > 0) yield return current.ToString();
                current.Clear().Append(line);
            }
        }
        if (current.Length > 0) yield return current.ToString();
    }

    private static string DecodeVCardValue(string value, bool quotedPrintable)
    {
        value = value.Replace("\\n", Environment.NewLine, StringComparison.OrdinalIgnoreCase).Replace("\\,", ",").Replace("\\;", ";").Trim();
        if (!quotedPrintable || !value.Contains('=')) return value;
        try
        {
            var bytes = new List<byte>();
            for (var i = 0; i < value.Length; i++)
            {
                if (value[i] == '=' && i + 2 < value.Length && byte.TryParse(value.Substring(i + 1, 2), System.Globalization.NumberStyles.HexNumber, null, out var b))
                {
                    bytes.Add(b);
                    i += 2;
                }
                else bytes.Add((byte)value[i]);
            }
            return Encoding.UTF8.GetString(bytes.ToArray());
        }
        catch { return value; }
    }

    private static IEnumerable<string> SplitEmails(string value) => (value ?? string.Empty)
        .Split([',', ';', '\n', '\r'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Select(ContactBookService.ExtractEmail)
        .Where(x => x.Contains('@'));

    private static string AppendNote(string notes, string label, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return notes;
        var addition = $"{label}: {value.Trim()}";
        if (notes.Contains(addition, StringComparison.OrdinalIgnoreCase)) return notes;
        return string.IsNullOrWhiteSpace(notes) ? addition : notes + "; " + addition;
    }

    private static string NormalizeHeader(string value) => value.Trim().Trim('\ufeff').ToLowerInvariant().Replace("_", " ").Replace("-", " ");
    private static bool LooksLikeJson(string content) => content.TrimStart().StartsWith('{') || content.TrimStart().StartsWith('[');
    private static bool LooksLikeXml(string content) => content.TrimStart().StartsWith('<') && !content.Contains("BEGIN:VCARD", StringComparison.OrdinalIgnoreCase);
    private static bool LooksLikeLdif(string content) => content.Contains("dn:", StringComparison.OrdinalIgnoreCase) && content.Contains("mail:", StringComparison.OrdinalIgnoreCase);
    private static string FirstNonEmpty(params string[] values) => values.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))?.Trim() ?? string.Empty;
}
