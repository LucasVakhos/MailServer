using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace GH.MailServer.Web.Services;

public sealed class WebhookService(IOptions<WebMailOptions> options, IHttpClientFactory httpClientFactory)
{
    private readonly WebMailOptions _options = options.Value;
    private readonly JsonSerializerOptions _json = new() { WriteIndented = true };
    private readonly object _lock = new();

    public IReadOnlyList<WebhookSubscription> List() => LoadSubscriptions();

    public IReadOnlyList<WebhookDeliveryLog> Deliveries(int take = 100)
    {
        var rows = LoadDeliveries();
        return rows.OrderByDescending(x => x.CreatedUtc).Take(Math.Clamp(take, 1, 500)).ToList();
    }

    public WebhookSubscription Add(string url, string events, string? secret = null)
    {
        var rows = LoadSubscriptions().ToList();
        var row = new WebhookSubscription(Guid.NewGuid().ToString("N"), url.Trim(), events.Trim(), secret?.Trim() ?? "", true, DateTimeOffset.UtcNow);
        rows.Add(row);
        SaveSubscriptions(rows);
        return row;
    }

    public bool Delete(string id)
    {
        var rows = LoadSubscriptions().Where(x => x.Id != id).ToList();
        SaveSubscriptions(rows);
        return true;
    }

    public void Publish(string eventName, object payload, string? eventId = null)
    {
        var rows = LoadSubscriptions().Where(x => x.Enabled && x.ListensTo(eventName)).ToList();
        if (rows.Count == 0) return;

        var envelope = new WebhookEnvelope(
            string.IsNullOrWhiteSpace(eventId) ? Guid.NewGuid().ToString("N") : eventId,
            eventName,
            DateTimeOffset.UtcNow,
            payload);

        var json = JsonSerializer.Serialize(envelope, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        foreach (var row in rows)
            _ = Task.Run(async () => await SendWithRetryAsync(row, envelope.Id, eventName, json));
    }

    public async Task<WebhookDeliveryLog> TestAsync(string url, string? secret = null)
    {
        var eventId = Guid.NewGuid().ToString("N");
        var json = JsonSerializer.Serialize(new WebhookEnvelope(eventId, "webhook.test", DateTimeOffset.UtcNow, new { ok = true, source = "GH.MailServer" }), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return await SendWithRetryAsync(new WebhookSubscription("test", url, "webhook.test", secret ?? "", true, DateTimeOffset.UtcNow), eventId, "webhook.test", json, maxAttempts: 1);
    }

    private async Task<WebhookDeliveryLog> SendWithRetryAsync(WebhookSubscription row, string eventId, string eventName, string json, int maxAttempts = 3)
    {
        WebhookDeliveryLog? last = null;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            last = await SendOnceAsync(row, eventId, eventName, json, attempt);
            if (last.Success) break;
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, attempt * 2)));
        }

        return last!;
    }

    private async Task<WebhookDeliveryLog> SendOnceAsync(WebhookSubscription row, string eventId, string eventName, string json, int attempt)
    {
        var started = DateTimeOffset.UtcNow;
        try
        {
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var request = new HttpRequestMessage(HttpMethod.Post, row.Url) { Content = content };
            request.Headers.TryAddWithoutValidation("X-GH-Mail-Event", eventName);
            request.Headers.TryAddWithoutValidation("X-GH-Mail-Event-Id", eventId);
            request.Headers.TryAddWithoutValidation("X-GH-Mail-Delivery", Guid.NewGuid().ToString("N"));
            if (!string.IsNullOrWhiteSpace(row.Secret))
                request.Headers.TryAddWithoutValidation("X-GH-Mail-Signature", BuildSignature(row.Secret, json));

            var client = httpClientFactory.CreateClient("webhooks");
            client.Timeout = TimeSpan.FromSeconds(10);
            using var response = await client.SendAsync(request);
            var statusCode = (int)response.StatusCode;
            var log = new WebhookDeliveryLog(Guid.NewGuid().ToString("N"), eventId, row.Id, eventName, row.Url, attempt, statusCode, response.IsSuccessStatusCode, response.ReasonPhrase ?? "", started, DateTimeOffset.UtcNow);
            AppendDelivery(log);
            return log;
        }
        catch (Exception ex)
        {
            var log = new WebhookDeliveryLog(Guid.NewGuid().ToString("N"), eventId, row.Id, eventName, row.Url, attempt, 0, false, ex.Message, started, DateTimeOffset.UtcNow);
            AppendDelivery(log);
            return log;
        }
    }

    private static string BuildSignature(string secret, string json)
    {
        var key = Encoding.UTF8.GetBytes(secret);
        var data = Encoding.UTF8.GetBytes(json);
        using var hmac = new HMACSHA256(key);
        return "sha256=" + Convert.ToHexString(hmac.ComputeHash(data)).ToLowerInvariant();
    }

    private IReadOnlyList<WebhookSubscription> LoadSubscriptions()
    {
        var path = GetSubscriptionsPath();
        if (!File.Exists(path)) return [];
        try { return JsonSerializer.Deserialize<List<WebhookSubscription>>(File.ReadAllText(path, Encoding.UTF8), _json) ?? []; }
        catch { return []; }
    }

    private void SaveSubscriptions(IReadOnlyList<WebhookSubscription> rows)
    {
        var path = GetSubscriptionsPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(rows, _json), Encoding.UTF8);
    }

    private IReadOnlyList<WebhookDeliveryLog> LoadDeliveries()
    {
        var path = GetDeliveriesPath();
        if (!File.Exists(path)) return [];
        try { return JsonSerializer.Deserialize<List<WebhookDeliveryLog>>(File.ReadAllText(path, Encoding.UTF8), _json) ?? []; }
        catch { return []; }
    }

    private void AppendDelivery(WebhookDeliveryLog log)
    {
        lock (_lock)
        {
            var rows = LoadDeliveries().ToList();
            rows.Add(log);
            if (rows.Count > 1000)
                rows = rows.OrderByDescending(x => x.CreatedUtc).Take(1000).OrderBy(x => x.CreatedUtc).ToList();

            var path = GetDeliveriesPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(rows, _json), Encoding.UTF8);
        }
    }

    private string GetSubscriptionsPath() => Path.Combine(Path.GetFullPath(_options.StorePath), "webhooks.json");
    private string GetDeliveriesPath() => Path.Combine(Path.GetFullPath(_options.StorePath), "webhook-deliveries.json");
}

public sealed record WebhookSubscription(string Id, string Url, string Events, string Secret, bool Enabled, DateTimeOffset CreatedUtc)
{
    public bool ListensTo(string eventName)
    {
        var parts = Events.Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Contains("*", StringComparer.OrdinalIgnoreCase) || parts.Contains(eventName, StringComparer.OrdinalIgnoreCase);
    }
}

public sealed record WebhookEnvelope(string Id, string Event, DateTimeOffset CreatedUtc, object Payload);

public sealed record WebhookDeliveryLog(
    string Id,
    string EventId,
    string SubscriptionId,
    string Event,
    string Url,
    int Attempt,
    int StatusCode,
    bool Success,
    string Message,
    DateTimeOffset CreatedUtc,
    DateTimeOffset FinishedUtc);
