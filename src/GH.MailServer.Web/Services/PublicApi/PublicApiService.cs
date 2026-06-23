using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace GH.MailServer.Web.Services.PublicApi;

public sealed class PublicApiService(OutboundQueueService queue, EventBusService events, TrackingService tracking, IOptions<WebMailOptions> options)
{
    private readonly WebMailOptions _options = options.Value;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public async Task<PublicSendResponse> SendAsync(ApiAuthResult auth, PublicSendRequest request, CancellationToken ct = default)
    {
        ValidateSend(request);
        var messageId = NewMessageId();
        var sandbox = SandboxMode.Parse(request.SandboxMode);
        var html = request.Html ?? request.Text ?? string.Empty;
        var isHtml = !string.IsNullOrWhiteSpace(request.Html);

        if (request.TrackOpens || request.TrackClicks)
        {
            html = tracking.RewriteHtml(messageId, html);
            isHtml = true;
        }

        if (sandbox.Deliver)
        {
            var attachments = request.Attachments.Select(x => new ComposeAttachment(
                x.FileName,
                string.IsNullOrWhiteSpace(x.ContentType) ? "application/octet-stream" : x.ContentType,
                Convert.FromBase64String(x.Base64))).ToList();
            await queue.EnqueueAsync(request.From, request.To, request.Subject ?? string.Empty, html, isHtml, attachments, ct);
        }

        var response = new PublicSendResponse(
            messageId,
            sandbox.Deliver ? "queued" : sandbox.ResponseStatus,
            auth.TenantId,
            request.From,
            request.To,
            sandbox.Mode,
            DateTimeOffset.UtcNow);

        events.Publish(sandbox.Deliver ? "public.message.queued" : "public.message.sandboxed", response, messageId, "public-api");
        return response;
    }

    public async Task<PublicBulkSendResponse> SendBulkAsync(ApiAuthResult auth, PublicBulkSendRequest request, CancellationToken ct = default)
    {
        if (request.Messages.Count == 0) throw new ArgumentException("Messages are required.");
        if (request.Messages.Count > 1000) throw new ArgumentException("Bulk send is limited to 1000 messages per request.");
        var results = new List<PublicSendResponse>();
        foreach (var message in request.Messages)
        {
            if (string.IsNullOrWhiteSpace(message.SandboxMode)) message.SandboxMode = request.SandboxMode;
            results.Add(await SendAsync(auth, message, ct));
        }
        return new PublicBulkSendResponse(Guid.NewGuid().ToString("N"), results.Count, results.Count(x => x.Status == "queued"), results.Count(x => x.Status != "queued"), results);
    }

    public PublicCampaignResponse CreateCampaign(ApiAuthResult auth, PublicCampaignRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name)) throw new ArgumentException("Campaign name is required.");
        var id = string.IsNullOrWhiteSpace(request.Id) ? Guid.NewGuid().ToString("N") : Safe(request.Id);
        var row = new PublicCampaignResponse(id, auth.TenantId, request.Name.Trim(), request.Subject ?? string.Empty, request.From ?? string.Empty, request.Tags, DateTimeOffset.UtcNow);
        var dir = Path.Combine(Path.GetFullPath(_options.CampaignsPath), "public");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, id + ".json"), JsonSerializer.Serialize(row, Json), Encoding.UTF8);
        events.Publish("public.campaign.created", row, id, "campaign");
        return row;
    }

    public PublicMessageStatus? GetMessage(string id)
    {
        var safe = Safe(id);
        foreach (var folder in new[] { "pending", "processing", "retrying", "sent", "bounced", "deadletter" })
        {
            var dir = Path.Combine(Path.GetFullPath(_options.QueuePath), folder);
            if (!Directory.Exists(dir)) continue;
            var file = Directory.EnumerateFiles(dir, "*.json").FirstOrDefault(x => Path.GetFileNameWithoutExtension(x).Contains(safe, StringComparison.OrdinalIgnoreCase));
            if (file is null) continue;
            return new PublicMessageStatus(id, folder, Path.GetFileName(file), File.GetLastWriteTimeUtc(file), tracking.GetMessage(id));
        }
        var stats = tracking.GetMessage(id);
        return stats.TotalOpens > 0 || stats.TotalClicks > 0 ? new PublicMessageStatus(id, "tracked", string.Empty, DateTime.UtcNow, stats) : null;
    }

    public PublicAnalyticsResponse GetAnalytics() => new(tracking.Dashboard(), DateTimeOffset.UtcNow);

    private static void ValidateSend(PublicSendRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.From)) throw new ArgumentException("From is required.");
        if (string.IsNullOrWhiteSpace(request.To)) throw new ArgumentException("To is required.");
        if (string.IsNullOrWhiteSpace(request.Subject)) throw new ArgumentException("Subject is required.");
        if (string.IsNullOrWhiteSpace(request.Text) && string.IsNullOrWhiteSpace(request.Html)) throw new ArgumentException("Text or Html body is required.");
    }

    private static string NewMessageId() => "msg_" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "_" + Guid.NewGuid().ToString("N")[..10];
    private static string Safe(string value) => string.Concat(value.Where(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.'));
}

public sealed class PublicSendRequest
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public string? Subject { get; set; }
    public string? Text { get; set; }
    public string? Html { get; set; }
    public bool TrackOpens { get; set; } = true;
    public bool TrackClicks { get; set; } = true;
    public string SandboxMode { get; set; } = "deliver";
    public Dictionary<string, string> Metadata { get; set; } = [];
    public List<PublicAttachmentRequest> Attachments { get; set; } = [];
}

public sealed class PublicBulkSendRequest
{
    public string SandboxMode { get; set; } = "deliver";
    public List<PublicSendRequest> Messages { get; set; } = [];
}

public sealed class PublicAttachmentRequest
{
    public string FileName { get; set; } = "attachment.bin";
    public string ContentType { get; set; } = "application/octet-stream";
    public string Base64 { get; set; } = "";
}

public sealed class PublicCampaignRequest
{
    public string? Id { get; set; }
    public string Name { get; set; } = "";
    public string? Subject { get; set; }
    public string? From { get; set; }
    public List<string> Tags { get; set; } = [];
}

public sealed record PublicSendResponse(string Id, string Status, string TenantId, string From, string To, string SandboxMode, DateTimeOffset CreatedUtc);
public sealed record PublicBulkSendResponse(string BatchId, int Total, int Queued, int Sandboxed, IReadOnlyList<PublicSendResponse> Messages);
public sealed record PublicCampaignResponse(string Id, string TenantId, string Name, string Subject, string From, IReadOnlyList<string> Tags, DateTimeOffset CreatedUtc);
public sealed record PublicMessageStatus(string Id, string State, string FileName, DateTime ModifiedUtc, TrackingMessageStats Tracking);
public sealed record PublicAnalyticsResponse(TrackingDashboard Tracking, DateTimeOffset Utc);

public sealed record SandboxMode(string Mode, bool Deliver, string ResponseStatus)
{
    public static SandboxMode Parse(string? value)
    {
        var mode = string.IsNullOrWhiteSpace(value) ? "deliver" : value.Trim().ToLowerInvariant();
        return mode switch
        {
            "accept" => new SandboxMode("accept", false, "accepted"),
            "simulate" => new SandboxMode("simulate", false, "simulated"),
            "do-not-deliver" or "do_not_deliver" or "no-delivery" => new SandboxMode("do-not-deliver", false, "suppressed"),
            _ => new SandboxMode("deliver", true, "queued")
        };
    }
}
