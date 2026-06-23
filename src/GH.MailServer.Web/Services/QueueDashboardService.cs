using System.Text.Json;
using Microsoft.Extensions.Options;

namespace GH.MailServer.Web.Services;

public sealed class QueueDashboardService(IOptions<WebMailOptions> options)
{
    private readonly WebMailOptions _options = options.Value;
    public QueueCounters Counters() => new(Count("pending"), Count("processing"), Count("retrying"), Count("sent"), Count("failed"), Count("bounced"), Count("deadletter"));
    public IReadOnlyList<QueueRow> List(string folder = "pending")
    {
        var dir = Path.Combine(Path.GetFullPath(_options.QueuePath), folder);
        if (!Directory.Exists(dir)) return [];
        return Directory.EnumerateFiles(dir, "*.json").OrderByDescending(File.GetCreationTimeUtc).Take(200).Select(path =>
        {
            try
            {
                var item = JsonSerializer.Deserialize<QueueItem>(File.ReadAllText(path), JsonOptions.Default) ?? new QueueItem();
                return new QueueRow(Path.GetFileName(path), folder, item.From, item.Recipient, item.Attempts, item.NextAttemptUtc, item.LastError);
            }
            catch { return new QueueRow(Path.GetFileName(path), folder, "", "", 0, DateTimeOffset.MinValue, "read error"); }
        }).ToList();
    }
    private int Count(string folder)
    {
        var dir = Path.Combine(Path.GetFullPath(_options.QueuePath), folder);
        return Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*.json").Count() : 0;
    }
}
public sealed record QueueCounters(int Pending, int Processing, int Retrying, int Sent, int Failed, int Bounced, int DeadLetter);
public sealed record QueueRow(string File, string Folder, string From, string Recipient, int Attempts, DateTimeOffset NextAttemptUtc, string LastError);
public sealed class QueueItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string MessageId { get; set; } = "";
    public string From { get; set; } = "";
    public string Recipient { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Eml { get; set; } = "";
    public string ThreadId { get; set; } = "";
    public string InReplyTo { get; set; } = "";
    public string References { get; set; } = "";
    public int Attempts { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset NextAttemptUtc { get; set; } = DateTimeOffset.UtcNow;
    public string LastError { get; set; } = "";
}
