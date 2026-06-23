using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace GH.MailServer.Web.Services;

public sealed class TrackingService(IOptions<WebMailOptions> options, EventBusService events)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly Regex AnchorRegex = new("<a\\s+([^>]*?)href=[\"'](?<url>https?://[^\"']+)[\"'](?<tail>[^>]*)>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private readonly WebMailOptions _options = options.Value;
    private readonly object _lock = new();

    public string RewriteHtml(string messageId, string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return html;
        var rewritten = AnchorRegex.Replace(html, match =>
        {
            var original = match.Groups["url"].Value;
            var link = CreateClickLink(messageId, original);
            return $"<a {match.Groups[1].Value}href=\"{WebUtility.HtmlEncode(link)}\"{match.Groups["tail"].Value}>";
        });

        var pixel = $"<img src=\"/track/open/{Uri.EscapeDataString(messageId)}.png\" width=\"1\" height=\"1\" alt=\"\" style=\"display:none\" />";
        return rewritten.Contains("</body>", StringComparison.OrdinalIgnoreCase)
            ? Regex.Replace(rewritten, "</body>", pixel + "</body>", RegexOptions.IgnoreCase)
            : rewritten + pixel;
    }

    public TrackingOpenResult RecordOpen(string messageId, HttpContext http)
    {
        var item = LoadMessage(messageId);
        var now = DateTimeOffset.UtcNow;
        var ip = GetIp(http);
        var ua = http.Request.Headers.UserAgent.ToString();
        item.FirstOpenUtc ??= now;
        item.LastOpenUtc = now;
        item.TotalOpens++;
        if (!string.IsNullOrWhiteSpace(ip)) item.UniqueOpenIps.Add(ip);
        item.OpenEvents.Add(new TrackingClientEvent(now, ip, ua));
        SaveMessage(item);
        events.Publish("mail.opened", new { messageId, item.TotalOpens, uniqueOpens = item.UniqueOpenIps.Count, ip, userAgent = ua }, messageId, "tracking");
        return new TrackingOpenResult(item.MessageId, item.TotalOpens, item.UniqueOpenIps.Count, item.FirstOpenUtc, item.LastOpenUtc);
    }

    public TrackingClickResult? RecordClick(string trackingId, HttpContext http)
    {
        var link = LoadLink(trackingId);
        if (link is null) return null;
        var item = LoadMessage(link.MessageId);
        var now = DateTimeOffset.UtcNow;
        var ip = GetIp(http);
        var ua = http.Request.Headers.UserAgent.ToString();
        link.ClickCount++;
        link.LastClickUtc = now;
        link.ClickEvents.Add(new TrackingClientEvent(now, ip, ua));
        SaveLink(link);
        item.TotalClicks++;
        if (!string.IsNullOrWhiteSpace(ip)) item.UniqueClickIps.Add(ip);
        item.LastClickUtc = now;
        SaveMessage(item);
        events.Publish("mail.clicked", new { trackingId, link.MessageId, url = link.OriginalUrl, link.ClickCount, ip, userAgent = ua }, link.MessageId, "tracking");
        return new TrackingClickResult(trackingId, link.MessageId, link.OriginalUrl, link.ClickCount, item.TotalClicks, item.UniqueClickIps.Count);
    }

    public string CreateClickLink(string messageId, string originalUrl)
    {
        var trackingId = Guid.NewGuid().ToString("N");
        SaveLink(new TrackingLink(trackingId, messageId, originalUrl, DateTimeOffset.UtcNow, null, 0, []));
        return "/track/click/" + trackingId;
    }

    public TrackingMessageStats GetMessage(string messageId)
    {
        var item = LoadMessage(messageId);
        var links = Directory.Exists(LinksFolder)
            ? Directory.EnumerateFiles(LinksFolder, "*.json").Select(ReadLink).Where(x => x is not null && x.MessageId == messageId).Cast<TrackingLink>().ToList()
            : [];
        return new TrackingMessageStats(item.MessageId, item.FirstOpenUtc, item.LastOpenUtc, item.LastClickUtc, item.TotalOpens, item.UniqueOpenIps.Count, item.TotalClicks, item.UniqueClickIps.Count, links);
    }

    public TrackingDashboard Dashboard()
    {
        var messages = Directory.Exists(MessagesFolder)
            ? Directory.EnumerateFiles(MessagesFolder, "*.json").Select(ReadMessage).ToList()
            : [];
        var links = Directory.Exists(LinksFolder)
            ? Directory.EnumerateFiles(LinksFolder, "*.json").Select(ReadLink).Where(x => x is not null).Cast<TrackingLink>().ToList()
            : [];
        var tracked = Math.Max(messages.Count, 1);
        var opened = messages.Count(x => x.TotalOpens > 0);
        var clicked = messages.Count(x => x.TotalClicks > 0);
        return new TrackingDashboard(messages.Count, opened, clicked, messages.Sum(x => x.TotalOpens), messages.Sum(x => x.TotalClicks), links.Count,
            Percent(opened, tracked), Percent(clicked, tracked), Percent(messages.Sum(x => x.TotalClicks), Math.Max(messages.Sum(x => x.TotalOpens), 1)));
    }

    public IReadOnlyList<TrackingTimelineItem> Timeline(string messageId)
    {
        var stats = GetMessage(messageId);
        var rows = new List<TrackingTimelineItem> { new("tracking.created", DateTimeOffset.UtcNow, messageId) };
        if (stats.FirstOpenUtc is not null) rows.Add(new("mail.opened.first", stats.FirstOpenUtc.Value, messageId));
        if (stats.LastOpenUtc is not null) rows.Add(new("mail.opened.last", stats.LastOpenUtc.Value, messageId));
        foreach (var link in stats.Links)
            foreach (var click in link.ClickEvents)
                rows.Add(new("mail.clicked", click.Utc, link.OriginalUrl));
        return rows.OrderBy(x => x.Utc).ToList();
    }

    private TrackingMessage LoadMessage(string messageId)
    {
        var path = MessagePath(messageId);
        if (!File.Exists(path)) return new TrackingMessage(messageId, null, null, null, 0, 0, [], [], []);
        try { return JsonSerializer.Deserialize<TrackingMessage>(File.ReadAllText(path), JsonOptions) ?? new TrackingMessage(messageId, null, null, null, 0, 0, [], [], []); }
        catch { return new TrackingMessage(messageId, null, null, null, 0, 0, [], [], []); }
    }

    private TrackingMessage ReadMessage(string path)
    {
        try { return JsonSerializer.Deserialize<TrackingMessage>(File.ReadAllText(path), JsonOptions) ?? new TrackingMessage(Path.GetFileNameWithoutExtension(path), null, null, null, 0, 0, [], [], []); }
        catch { return new TrackingMessage(Path.GetFileNameWithoutExtension(path), null, null, null, 0, 0, [], [], []); }
    }

    private TrackingLink? LoadLink(string trackingId) => ReadLink(LinkPath(trackingId));
    private TrackingLink? ReadLink(string path)
    {
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<TrackingLink>(File.ReadAllText(path), JsonOptions); }
        catch { return null; }
    }

    private void SaveMessage(TrackingMessage item)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(MessagesFolder);
            File.WriteAllText(MessagePath(item.MessageId), JsonSerializer.Serialize(item, JsonOptions), Encoding.UTF8);
        }
    }

    private void SaveLink(TrackingLink link)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(LinksFolder);
            File.WriteAllText(LinkPath(link.TrackingId), JsonSerializer.Serialize(link, JsonOptions), Encoding.UTF8);
        }
    }

    private string MessagePath(string id) => Path.Combine(MessagesFolder, Safe(id) + ".json");
    private string LinkPath(string id) => Path.Combine(LinksFolder, Safe(id) + ".json");
    private string MessagesFolder => Path.Combine(Path.GetFullPath(_options.StorePath), "tracking", "messages");
    private string LinksFolder => Path.Combine(Path.GetFullPath(_options.StorePath), "tracking", "links");
    private static string Safe(string value) => string.Concat(value.Where(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.'));
    private static string GetIp(HttpContext http) => http.Request.Headers["X-Forwarded-For"].FirstOrDefault()?.Split(',')[0].Trim() ?? http.Connection.RemoteIpAddress?.ToString() ?? "";
    private static decimal Percent(int value, int total) => total <= 0 ? 0 : Math.Round(value * 100m / total, 2);
}

public sealed class TrackingMessage(string messageId, DateTimeOffset? firstOpenUtc, DateTimeOffset? lastOpenUtc, DateTimeOffset? lastClickUtc, int totalOpens, int totalClicks, HashSet<string> uniqueOpenIps, HashSet<string> uniqueClickIps, List<TrackingClientEvent> openEvents)
{
    public string MessageId { get; set; } = messageId;
    public DateTimeOffset? FirstOpenUtc { get; set; } = firstOpenUtc;
    public DateTimeOffset? LastOpenUtc { get; set; } = lastOpenUtc;
    public DateTimeOffset? LastClickUtc { get; set; } = lastClickUtc;
    public int TotalOpens { get; set; } = totalOpens;
    public int TotalClicks { get; set; } = totalClicks;
    public HashSet<string> UniqueOpenIps { get; set; } = uniqueOpenIps;
    public HashSet<string> UniqueClickIps { get; set; } = uniqueClickIps;
    public List<TrackingClientEvent> OpenEvents { get; set; } = openEvents;
}

public sealed class TrackingLink(string trackingId, string messageId, string originalUrl, DateTimeOffset createdUtc, DateTimeOffset? lastClickUtc, int clickCount, List<TrackingClientEvent> clickEvents)
{
    public string TrackingId { get; set; } = trackingId;
    public string MessageId { get; set; } = messageId;
    public string OriginalUrl { get; set; } = originalUrl;
    public DateTimeOffset CreatedUtc { get; set; } = createdUtc;
    public DateTimeOffset? LastClickUtc { get; set; } = lastClickUtc;
    public int ClickCount { get; set; } = clickCount;
    public List<TrackingClientEvent> ClickEvents { get; set; } = clickEvents;
}

public sealed record TrackingClientEvent(DateTimeOffset Utc, string Ip, string UserAgent);
public sealed record TrackingOpenResult(string MessageId, int TotalOpens, int UniqueOpens, DateTimeOffset? FirstOpenUtc, DateTimeOffset? LastOpenUtc);
public sealed record TrackingClickResult(string TrackingId, string MessageId, string OriginalUrl, int LinkClicks, int TotalMessageClicks, int UniqueClicks);
public sealed record TrackingMessageStats(string MessageId, DateTimeOffset? FirstOpenUtc, DateTimeOffset? LastOpenUtc, DateTimeOffset? LastClickUtc, int TotalOpens, int UniqueOpens, int TotalClicks, int UniqueClicks, IReadOnlyList<TrackingLink> Links);
public sealed record TrackingDashboard(int TrackedMessages, int OpenedMessages, int ClickedMessages, int TotalOpens, int TotalClicks, int TrackedLinks, decimal OpenRate, decimal ClickRate, decimal ClickToOpenRate);
public sealed record TrackingTimelineItem(string Event, DateTimeOffset Utc, string Details);
