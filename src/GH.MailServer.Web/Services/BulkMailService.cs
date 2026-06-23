using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace GH.MailServer.Web.Services;

public sealed class BulkMailService(OutboundQueueService queue, EventBusService events)
{
    public async Task<BulkSendResult> EnqueueBulkAsync(ApiBulkSendRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.From))
            throw new ArgumentException("From is required.");
        if (string.IsNullOrWhiteSpace(request.Subject))
            throw new ArgumentException("Subject is required.");
        if (string.IsNullOrWhiteSpace(request.PlainTemplate) && string.IsNullOrWhiteSpace(request.HtmlTemplate))
            throw new ArgumentException("PlainTemplate or HtmlTemplate is required.");

        var recipients = new List<BulkRecipient>();
        recipients.AddRange(request.Recipients.Where(x => !string.IsNullOrWhiteSpace(x.Email)));

        if (!string.IsNullOrWhiteSpace(request.RecipientsXlsxBase64))
        {
            var bytes = Convert.FromBase64String(request.RecipientsXlsxBase64);
            recipients.AddRange(XlsxRecipientReader.Read(bytes));
        }

        recipients = recipients
            .Where(x => !string.IsNullOrWhiteSpace(x.Email))
            .GroupBy(x => x.Email.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        if (recipients.Count == 0)
            throw new ArgumentException("Recipients list is empty. Use Recipients or RecipientsXlsxBase64 with Email and optional Name columns.");

        var attachments = request.Attachments.Select(x => new ComposeAttachment(
            string.IsNullOrWhiteSpace(x.FileName) ? "attachment.bin" : x.FileName,
            string.IsNullOrWhiteSpace(x.ContentType) ? GuessContentType(x.FileName) : x.ContentType,
            Convert.FromBase64String(x.Base64))).ToList();

        var rows = new List<BulkSendRow>();
        foreach (var recipient in recipients)
        {
            ct.ThrowIfCancellationRequested();
            var name = string.IsNullOrWhiteSpace(recipient.Name) ? recipient.Email : recipient.Name.Trim();
            var isHtml = !string.IsNullOrWhiteSpace(request.HtmlTemplate);
            var body = isHtml ? request.HtmlTemplate! : request.PlainTemplate!;
            body = ApplyTemplate(body, name, recipient.Email, recipient.Fields);

            var subject = ApplyTemplate(request.Subject, name, recipient.Email, recipient.Fields);
            var path = await queue.EnqueueAsync(request.From, recipient.Email, subject, body, isHtml, attachments, ct);
            rows.Add(new BulkSendRow(recipient.Email, name, Path.GetFileName(path), "Queued"));
        }

        var result = new BulkSendResult(rows.Count, rows, DateTimeOffset.UtcNow);
        events.Publish("bulk.queue.enqueued", new { result.Total, request.From, request.Subject }, request.From, "queue");
        return result;
    }

    private static string ApplyTemplate(string template, string name, string email, IReadOnlyDictionary<string, string> fields)
    {
        var result = template.Replace("##NAME##", name, StringComparison.OrdinalIgnoreCase)
                             .Replace("##EMAIL##", email, StringComparison.OrdinalIgnoreCase);
        foreach (var (key, value) in fields)
            result = result.Replace("##" + key.ToUpperInvariant() + "##", value, StringComparison.OrdinalIgnoreCase);
        return result;
    }

    private static string GuessContentType(string? fileName)
    {
        var ext = Path.GetExtension(fileName ?? "").ToLowerInvariant();
        return ext switch
        {
            ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ".xls" => "application/vnd.ms-excel",
            ".pdf" => "application/pdf",
            ".txt" => "text/plain",
            ".csv" => "text/csv",
            ".html" or ".htm" => "text/html",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            _ => "application/octet-stream"
        };
    }
}

internal static class XlsxRecipientReader
{
    public static IReadOnlyList<BulkRecipient> Read(byte[] xlsx)
    {
        using var ms = new MemoryStream(xlsx);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);
        var sharedStrings = ReadSharedStrings(zip);
        var sheetEntry = zip.GetEntry("xl/worksheets/sheet1.xml") ?? zip.Entries.FirstOrDefault(x => x.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase) && x.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase));
        if (sheetEntry is null) return [];

        using var stream = sheetEntry.Open();
        var doc = XDocument.Load(stream);
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        var rows = doc.Descendants(ns + "row").ToList();
        if (rows.Count == 0) return [];

        var table = rows.Select(row => row.Elements(ns + "c").Select(c => ReadCell(c, sharedStrings, ns)).ToList()).ToList();
        if (table.Count == 0) return [];

        var headers = table[0].Select(NormalizeHeader).ToList();
        var emailIndex = FindHeader(headers, "email", "e-mail", "mail", "to", "recipient", "адрес", "почта");
        var nameIndex = FindHeader(headers, "name", "full name", "display name", "fio", "фио", "имя");
        if (emailIndex < 0) emailIndex = 0;

        var result = new List<BulkRecipient>();
        foreach (var row in table.Skip(1))
        {
            var email = Get(row, emailIndex).Trim();
            if (string.IsNullOrWhiteSpace(email) || !email.Contains('@')) continue;
            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < headers.Count && i < row.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(headers[i])) continue;
                fields[headers[i]] = row[i];
            }
            result.Add(new BulkRecipient
            {
                Email = email,
                Name = nameIndex >= 0 ? Get(row, nameIndex).Trim() : "",
                Fields = fields
            });
        }
        return result;
    }

    private static List<string> ReadSharedStrings(ZipArchive zip)
    {
        var entry = zip.GetEntry("xl/sharedStrings.xml");
        if (entry is null) return [];
        using var stream = entry.Open();
        var doc = XDocument.Load(stream);
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        return doc.Descendants(ns + "si").Select(si => string.Concat(si.Descendants(ns + "t").Select(t => WebUtility.HtmlDecode(t.Value)))).ToList();
    }

    private static string ReadCell(XElement cell, IReadOnlyList<string> sharedStrings, XNamespace ns)
    {
        var type = cell.Attribute("t")?.Value;
        var value = cell.Element(ns + "v")?.Value ?? cell.Element(ns + "is")?.Descendants(ns + "t").FirstOrDefault()?.Value ?? "";
        if (type == "s" && int.TryParse(value, out var index) && index >= 0 && index < sharedStrings.Count)
            return sharedStrings[index];
        return value;
    }

    private static int FindHeader(IReadOnlyList<string> headers, params string[] names)
    {
        for (var i = 0; i < headers.Count; i++)
            if (names.Any(x => headers[i].Equals(x, StringComparison.OrdinalIgnoreCase))) return i;
        return -1;
    }

    private static string NormalizeHeader(string value) => value.Trim().Trim('#').ToLowerInvariant();
    private static string Get(IReadOnlyList<string> row, int index) => index >= 0 && index < row.Count ? row[index] : "";
}

public sealed class ApiBulkSendRequest
{
    public string From { get; set; } = "";
    public string Subject { get; set; } = "";
    public string? PlainTemplate { get; set; }
    public string? HtmlTemplate { get; set; }
    public string? RecipientsXlsxBase64 { get; set; }
    public List<BulkRecipient> Recipients { get; set; } = [];
    public List<BulkAttachmentRequest> Attachments { get; set; } = [];
}

public sealed class BulkAttachmentRequest
{
    public string FileName { get; set; } = "attachment.bin";
    public string ContentType { get; set; } = "application/octet-stream";
    public string Base64 { get; set; } = "";
}

public sealed class BulkRecipient
{
    public string Email { get; set; } = "";
    public string Name { get; set; } = "";
    public Dictionary<string, string> Fields { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record BulkSendResult(int Total, IReadOnlyList<BulkSendRow> Items, DateTimeOffset CreatedUtc);
public sealed record BulkSendRow(string Email, string Name, string QueueFile, string Status);
