using System.Text.Json;
using Microsoft.Extensions.Options;

namespace GH.MailServer.Web.Services;

public sealed class EventBusService(IOptions<WebMailOptions> options, WebhookService webhooks)
{
    private readonly WebMailOptions _options = options.Value;
    private readonly JsonSerializerOptions _json = new() { WriteIndented = true };
    private readonly object _lock = new();

    public IReadOnlyList<MailEventRecord> Recent(int take = 100)
    {
        var rows = Load();
        return rows.OrderByDescending(x => x.CreatedUtc).Take(Math.Clamp(take, 1, 500)).ToList();
    }

    public MailEventRecord Publish(string eventName, object payload, string? aggregateId = null, string? mailbox = null)
    {
        var record = new MailEventRecord(
            Guid.NewGuid().ToString("N"),
            eventName.Trim(),
            DateTimeOffset.UtcNow,
            string.IsNullOrWhiteSpace(aggregateId) ? "mail" : aggregateId.Trim(),
            mailbox ?? "",
            JsonSerializer.SerializeToElement(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        Append(record);
        webhooks.Publish(record.Event, record.Payload, record.Id);
        return record;
    }

    public void Clear()
    {
        var path = GetPath();
        if (File.Exists(path)) File.Delete(path);
    }

    private IReadOnlyList<MailEventRecord> Load()
    {
        var path = GetPath();
        if (!File.Exists(path)) return [];
        try { return JsonSerializer.Deserialize<List<MailEventRecord>>(File.ReadAllText(path), _json) ?? []; }
        catch { return []; }
    }

    private void Append(MailEventRecord record)
    {
        lock (_lock)
        {
            var rows = Load().ToList();
            rows.Add(record);
            if (rows.Count > 1000)
                rows = rows.OrderByDescending(x => x.CreatedUtc).Take(1000).OrderBy(x => x.CreatedUtc).ToList();

            var path = GetPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(rows, _json));
        }
    }

    private string GetPath() => Path.Combine(Path.GetFullPath(_options.StorePath), "events.json");
}

public sealed record MailEventRecord(
    string Id,
    string Event,
    DateTimeOffset CreatedUtc,
    string AggregateId,
    string Mailbox,
    JsonElement Payload);
