using System.Text.Json;
using Microsoft.Extensions.Options;

namespace GH.MailServer.Web.Services;

public sealed class ContactBookService(IOptions<WebMailOptions> options)
{
    private readonly WebMailOptions _options = options.Value;
    private readonly JsonSerializerOptions _json = new() { WriteIndented = true };

    public IReadOnlyList<ContactRow> List(string ownerEmail, string? search = null)
    {
        var contacts = Load(ownerEmail)
            .OrderBy(x => x.Name)
            .ThenBy(x => x.Email)
            .ToList();

        if (!string.IsNullOrWhiteSpace(search))
        {
            contacts = contacts.Where(x =>
                    x.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                    x.Email.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                    x.Tags.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                    x.Group.Contains(search, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        return contacts;
    }

    public ContactRow? Get(string ownerEmail, string id) => Load(ownerEmail).FirstOrDefault(x => x.Id == id);

    public void Save(string ownerEmail, ContactEditModel model)
    {
        var contacts = Load(ownerEmail).ToList();
        var id = string.IsNullOrWhiteSpace(model.Id) ? Guid.NewGuid().ToString("N") : model.Id;
        var row = new ContactRow(
            id,
            model.Name.Trim(),
            model.Email.Trim(),
            model.Group.Trim(),
            model.Tags.Trim(),
            model.Notes.Trim(),
            DateTime.UtcNow);

        var index = contacts.FindIndex(x => x.Id == id);
        if (index >= 0) contacts[index] = row;
        else contacts.Add(row);
        SaveAll(ownerEmail, contacts);
    }

    public void Delete(string ownerEmail, string id)
    {
        var contacts = Load(ownerEmail).Where(x => x.Id != id).ToList();
        SaveAll(ownerEmail, contacts);
    }

    public ContactImportResult ImportFromMailRows(string ownerEmail, IEnumerable<MailRow> rows, string sourceName = "Mail")
    {
        var imported = new List<ImportedContact>();
        foreach (var row in rows)
        {
            Add(row.From, "from");
            Add(row.To, "to");
        }

        return ImportContacts(ownerEmail, imported, "Auto");

        void Add(string address, string direction)
        {
            foreach (var email in SplitAddresses(address))
            {
                var name = GuessName(address, email);
                imported.Add(new ImportedContact(name, email, "Auto", $"auto, {direction}", $"Импортировано из {sourceName}"));
            }
        }
    }


    public ContactImportResult ImportContacts(string ownerEmail, IEnumerable<ImportedContact> imported, string defaultGroup = "Imported")
    {
        var contacts = Load(ownerEmail).ToList();
        var added = 0;
        var updated = 0;
        var skipped = 0;
        var invalid = 0;

        foreach (var item in imported)
        {
            var email = ExtractEmail(item.Email ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(email) || !email.Contains('@'))
            {
                invalid++;
                continue;
            }

            var name = string.IsNullOrWhiteSpace(item.Name) ? email.Split('@')[0] : item.Name.Trim();
            var group = string.IsNullOrWhiteSpace(item.Group) ? defaultGroup : item.Group.Trim();
            var tags = string.IsNullOrWhiteSpace(item.Tags) ? "import" : item.Tags.Trim();
            var notes = item.Notes?.Trim() ?? string.Empty;

            var index = contacts.FindIndex(x => x.Email.Equals(email, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                var current = contacts[index];
                var merged = current with
                {
                    Name = string.IsNullOrWhiteSpace(current.Name) || current.Name.Equals(current.Email.Split('@')[0], StringComparison.OrdinalIgnoreCase) ? name : current.Name,
                    Group = MergeText(current.Group, group),
                    Tags = MergeText(current.Tags, tags),
                    Notes = MergeNotes(current.Notes, notes),
                    UpdatedUtc = DateTime.UtcNow
                };

                if (merged.Equals(current))
                {
                    skipped++;
                }
                else
                {
                    contacts[index] = merged;
                    updated++;
                }
            }
            else
            {
                contacts.Add(new ContactRow(Guid.NewGuid().ToString("N"), name, email, group, tags, notes, DateTime.UtcNow));
                added++;
            }
        }

        SaveAll(ownerEmail, contacts);
        return new ContactImportResult(added, updated, skipped, invalid, contacts.Count);
    }

    private IReadOnlyList<ContactRow> Load(string ownerEmail)
    {
        var path = GetPath(ownerEmail);
        if (!File.Exists(path)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<ContactRow>>(File.ReadAllText(path), _json) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private void SaveAll(string ownerEmail, IReadOnlyList<ContactRow> contacts)
    {
        var path = GetPath(ownerEmail);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(contacts, _json));
    }

    private string GetPath(string ownerEmail) => Path.Combine(Path.GetFullPath(_options.StorePath), SafeName(ownerEmail), "contacts.json");
    private static string SafeName(string value) => new string(value.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch).ToArray()).Replace('@', '_');


    private static string MergeText(string current, string incoming)
    {
        if (string.IsNullOrWhiteSpace(incoming)) return current;
        if (string.IsNullOrWhiteSpace(current)) return incoming;

        var parts = current.Split([',', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
        foreach (var item in incoming.Split([',', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!parts.Any(x => x.Equals(item, StringComparison.OrdinalIgnoreCase)))
                parts.Add(item);
        }

        return string.Join(", ", parts);
    }

    private static string MergeNotes(string current, string incoming)
    {
        if (string.IsNullOrWhiteSpace(incoming)) return current;
        if (string.IsNullOrWhiteSpace(current)) return incoming;
        if (current.Contains(incoming, StringComparison.OrdinalIgnoreCase)) return current;
        return current + Environment.NewLine + incoming;
    }

    public static string ExtractEmail(string value)
    {
        value = value.Trim();
        var lt = value.IndexOf('<');
        var gt = value.IndexOf('>');
        if (lt >= 0 && gt > lt) value = value[(lt + 1)..gt];
        return value.Trim().Trim('"');
    }

    private static IEnumerable<string> SplitAddresses(string value) => (value ?? string.Empty)
        .Split([',', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Select(ExtractEmail)
        .Where(x => !string.IsNullOrWhiteSpace(x) && x.Contains('@'))
        .Distinct(StringComparer.OrdinalIgnoreCase);

    private static string GuessName(string rawAddress, string email)
    {
        var lt = rawAddress.IndexOf('<');
        if (lt > 0)
        {
            var name = rawAddress[..lt].Trim().Trim('"');
            if (!string.IsNullOrWhiteSpace(name)) return name;
        }

        return email.Split('@')[0];
    }
}

public sealed record ContactRow(string Id, string Name, string Email, string Group, string Tags, string Notes, DateTime UpdatedUtc);

public sealed class ContactEditModel
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
    public string Group { get; set; } = "";
    public string Tags { get; set; } = "";
    public string Notes { get; set; } = "";
}

public sealed record ImportedContact(string Name, string Email, string Group, string Tags, string Notes);

public sealed record ContactImportResult(int Added, int Updated, int Skipped, int Invalid, int Total);
