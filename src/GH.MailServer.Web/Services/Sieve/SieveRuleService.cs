using System.Text.Json;
using Microsoft.Extensions.Options;

namespace GH.MailServer.Web.Services.Sieve;

public sealed class SieveRuleService(IOptions<WebMailOptions> options)
{
    private readonly string _storeRoot = options.Value.StorePath;

    public SieveRuleDocument Get(string email)
    {
        var path = GetPath(email);
        if (!File.Exists(path))
            return SieveRuleDocument.Default();

        try
        {
            return JsonSerializer.Deserialize<SieveRuleDocument>(File.ReadAllText(path), SerializerOptions) ?? SieveRuleDocument.Default();
        }
        catch
        {
            return SieveRuleDocument.Default();
        }
    }

    public void Save(string email, SieveRuleDocument document)
    {
        var path = GetPath(email);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(document, SerializerOptions));
    }

    public string GetPath(string email) => Path.Combine(_storeRoot, "sieve", SafeName(email) + ".json");

    private static string SafeName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(value.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Replace('@', '_');
    }

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };
}

public sealed class SieveRuleDocument
{
    public bool Enabled { get; set; } = true;
    public List<SieveRuleItem> Rules { get; set; } = [];
    public VacationRuleItem Vacation { get; set; } = new();

    public static SieveRuleDocument Default() => new()
    {
        Enabled = true,
        Rules =
        [
            new SieveRuleItem { Name = "Spam score", SpamScoreMin = 5, Mailbox = "Spam", Stop = true },
            new SieveRuleItem { Name = "GitHub notifications", Field = "from", Contains = "github", Mailbox = "Notifications/GitHub", Stop = true }
        ]
    };
}

public sealed class SieveRuleItem
{
    public bool Enabled { get; set; } = true;
    public string Name { get; set; } = "Rule";
    public string Field { get; set; } = "subject";
    public string Contains { get; set; } = "";
    public string Mailbox { get; set; } = "Inbox";
    public bool MarkSeen { get; set; }
    public bool Stop { get; set; } = true;
    public double? SpamScoreMin { get; set; }
}

public sealed class VacationRuleItem
{
    public bool Enabled { get; set; }
    public string Subject { get; set; } = "Auto reply";
    public string Body { get; set; } = "I am away and will reply later.";
    public int IntervalDays { get; set; } = 7;
}
