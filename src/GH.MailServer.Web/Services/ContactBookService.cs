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

    public void ImportFromMailRows(string ownerEmail, IEnumerable<MailRow> rows)
    {
        var contacts = Load(ownerEmail).ToList();
        foreach (var row in rows)
        {
            TryAdd(row.From);
            TryAdd(row.To);
        }
        SaveAll(ownerEmail, contacts);

        void TryAdd(string address)
        {
            address = ExtractEmail(address);
            if (string.IsNullOrWhiteSpace(address)) return;
            if (contacts.Any(x => x.Email.Equals(address, StringComparison.OrdinalIgnoreCase))) return;
            contacts.Add(new ContactRow(Guid.NewGuid().ToString("N"), address.Split('@')[0], address, "Auto", "auto", "Импортировано из писем", DateTime.UtcNow));
        }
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

    public static string ExtractEmail(string value)
    {
        value = value.Trim();
        var lt = value.IndexOf('<');
        var gt = value.IndexOf('>');
        if (lt >= 0 && gt > lt) value = value[(lt + 1)..gt];
        return value.Trim().Trim('"');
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
