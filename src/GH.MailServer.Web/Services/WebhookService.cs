using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace GH.MailServer.Web.Services;

public sealed class WebhookService(IOptions<WebMailOptions> options, IHttpClientFactory httpClientFactory)
{
    private readonly WebMailOptions _options = options.Value;
    private readonly JsonSerializerOptions _json = new() { WriteIndented = true };

    public IReadOnlyList<WebhookSubscription> List() => Load();

    public WebhookSubscription Add(string url, string events, string? secret = null)
    {
        var rows = Load().ToList();
        var row = new WebhookSubscription(Guid.NewGuid().ToString("N"), url.Trim(), events.Trim(), secret?.Trim() ?? "", true, DateTimeOffset.UtcNow);
        rows.Add(row);
        Save(rows);
        return row;
    }

    public bool Delete(string id)
    {
        var rows = Load().Where(x => x.Id != id).ToList();
        Save(rows);
        return true;
    }

    public void Publish(string eventName, object payload)
    {
        var rows = Load().Where(x => x.Enabled && x.ListensTo(eventName)).ToList();
        if (rows.Count == 0) return;

        var envelope = new WebhookEnvelope(eventName, DateTimeOffset.UtcNow, payload);
        var json = JsonSerializer.Serialize(envelope, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        foreach (var row in rows)
        {
            _ = Task.Run(async () => await SendAsync(row, json));
        }
    }

    private async Task SendAsync(WebhookSubscription row, string json)
    {
        try
        {
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var request = new HttpRequestMessage(HttpMethod.Post, row.Url) { Content = content };
            request.Headers.TryAddWithoutValidation("X-GH-Mail-Event", row.Events);
            if (!string.IsNullOrWhiteSpace(row.Secret)) request.Headers.TryAddWithoutValidation("X-GH-Mail-Secret", row.Secret);
            var client = httpClientFactory.CreateClient("webhooks");
            client.Timeout = TimeSpan.FromSeconds(10);
            using var _ = await client.SendAsync(request);
        }
        catch
        {
            // Webhook delivery must never break the mail/web flow.
        }
    }

    private IReadOnlyList<WebhookSubscription> Load()
    {
        var path = GetPath();
        if (!File.Exists(path)) return [];
        try { return JsonSerializer.Deserialize<List<WebhookSubscription>>(File.ReadAllText(path, Encoding.UTF8), _json) ?? []; }
        catch { return []; }
    }

    private void Save(IReadOnlyList<WebhookSubscription> rows)
    {
        var path = GetPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(rows, _json), Encoding.UTF8);
    }

    private string GetPath() => Path.Combine(Path.GetFullPath(_options.StorePath), "webhooks.json");
}

public sealed record WebhookSubscription(string Id, string Url, string Events, string Secret, bool Enabled, DateTimeOffset CreatedUtc)
{
    public bool ListensTo(string eventName)
    {
        var parts = Events.Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Contains("*", StringComparer.OrdinalIgnoreCase) || parts.Contains(eventName, StringComparer.OrdinalIgnoreCase);
    }
}

public sealed record WebhookEnvelope(string Event, DateTimeOffset CreatedUtc, object Payload);
