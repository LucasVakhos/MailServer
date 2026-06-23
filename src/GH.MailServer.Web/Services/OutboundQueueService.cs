using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace GH.MailServer.Web.Services;

public sealed class OutboundQueueService(IOptions<WebMailOptions> options)
{
    private readonly WebMailOptions _options = options.Value;

    public async Task<string> EnqueueAsync(string from, string to, string subject, string body, bool isHtml, IReadOnlyList<ComposeAttachment> attachments, CancellationToken ct = default)
        => await EnqueueAsync(from, to, subject, body, isHtml, attachments, threadId: null, inReplyTo: null, references: null, ct: ct);

    public async Task<string> EnqueueAsync(string from, string to, string subject, string body, bool isHtml, IReadOnlyList<ComposeAttachment> attachments, string? threadId, string? inReplyTo, string? references, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Folder("pending"));

        var id = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "-" + Guid.NewGuid().ToString("N")[..8];
        var item = new QueueItem
        {
            Id = id,
            MessageId = id,
            From = from,
            Recipient = to,
            Subject = subject,
            Eml = MailStoreWebService.BuildEml(from, to, subject, body, isHtml, attachments, id, threadId, inReplyTo, references),
            ThreadId = threadId ?? "",
            InReplyTo = inReplyTo ?? "",
            References = references ?? "",
            CreatedUtc = DateTimeOffset.UtcNow,
            NextAttemptUtc = DateTimeOffset.UtcNow
        };

        var path = Path.Combine(Folder("pending"), id + ".json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(item, JsonOptions.Default), Encoding.UTF8, ct);

        if (attachments.Count > 0)
        {
            var attachmentRoot = Path.Combine(Folder("pending"), id + ".files");
            Directory.CreateDirectory(attachmentRoot);
            foreach (var file in attachments)
                await File.WriteAllBytesAsync(Path.Combine(attachmentRoot, file.SafeStoredName), file.Content, ct);
        }

        return path;
    }

    public IReadOnlyList<string> TakePending(int max)
    {
        Directory.CreateDirectory(Folder("pending"));
        Directory.CreateDirectory(Folder("processing"));

        var result = new List<string>();
        var candidates = Directory.EnumerateFiles(Folder("pending"), "*.json").Concat(Directory.Exists(Folder("retrying")) ? Directory.EnumerateFiles(Folder("retrying"), "*.json") : []);
        foreach (var path in candidates.OrderBy(File.GetCreationTimeUtc).Take(Math.Max(1, max)))
        {
            var dest = Path.Combine(Folder("processing"), Path.GetFileName(path));
            try
            {
                File.Move(path, dest);
                MoveAttachments(path, dest);
                result.Add(dest);
            }
            catch
            {
                // Another worker may have taken the file. Safe to skip.
            }
        }
        return result;
    }

    public QueueItem Read(string path) => JsonSerializer.Deserialize<QueueItem>(File.ReadAllText(path), JsonOptions.Default) ?? new QueueItem();

    public void MarkSent(string processingPath, QueueItem item) => MoveWithUpdate(processingPath, "sent", item);

    public void MarkFailed(string processingPath, QueueItem item) => MoveWithUpdate(processingPath, "deadletter", item);

    public void MarkBounced(string processingPath, QueueItem item) => MoveWithUpdate(processingPath, "bounced", item);

    public bool Replay(string folder, string fileName)
    {
        var safeFolder = string.IsNullOrWhiteSpace(folder) ? "deadletter" : Path.GetFileName(folder);
        var safeFile = Path.GetFileName(fileName);
        var source = Path.Combine(Folder(safeFolder), safeFile);
        if (!File.Exists(source)) return false;

        var item = Read(source);
        item.Attempts = 0;
        item.LastError = "";
        item.NextAttemptUtc = DateTimeOffset.UtcNow;

        File.WriteAllText(source, JsonSerializer.Serialize(item, JsonOptions.Default), Encoding.UTF8);
        var dest = Path.Combine(Folder("pending"), safeFile);
        Directory.CreateDirectory(Folder("pending"));
        if (File.Exists(dest)) dest = Path.Combine(Folder("pending"), Path.GetFileNameWithoutExtension(safeFile) + "-replay-" + Guid.NewGuid().ToString("N")[..8] + ".json");
        File.Move(source, dest);
        MoveAttachments(source, dest);
        return true;
    }

    public void RetryLater(string processingPath, QueueItem item)
    {
        item.NextAttemptUtc = DateTimeOffset.UtcNow.Add(RetryDelay(item.Attempts));
        MoveWithUpdate(processingPath, "retrying", item);
    }

    private void MoveWithUpdate(string source, string targetFolder, QueueItem item)
    {
        var folder = Folder(targetFolder);
        Directory.CreateDirectory(folder);
        File.WriteAllText(source, JsonSerializer.Serialize(item, JsonOptions.Default), Encoding.UTF8);
        var dest = Path.Combine(folder, Path.GetFileName(source));
        if (File.Exists(dest)) File.Delete(dest);
        File.Move(source, dest);
        MoveAttachments(source, dest);
    }

    private void MoveAttachments(string sourceJson, string destJson)
    {
        var source = Path.Combine(Path.GetDirectoryName(sourceJson)!, Path.GetFileNameWithoutExtension(sourceJson) + ".files");
        if (!Directory.Exists(source)) return;

        var dest = Path.Combine(Path.GetDirectoryName(destJson)!, Path.GetFileNameWithoutExtension(destJson) + ".files");
        if (Directory.Exists(dest)) Directory.Delete(dest, recursive: true);
        Directory.Move(source, dest);
    }

    private static TimeSpan RetryDelay(int attempts)
    {
        var schedule = new[]
        {
            TimeSpan.FromMinutes(1),
            TimeSpan.FromMinutes(5),
            TimeSpan.FromMinutes(15),
            TimeSpan.FromMinutes(30),
            TimeSpan.FromHours(1),
            TimeSpan.FromHours(6),
            TimeSpan.FromHours(24)
        };
        var index = Math.Clamp(attempts - 1, 0, schedule.Length - 1);
        return schedule[index];
    }

    private string Folder(string name) => Path.Combine(Path.GetFullPath(_options.QueuePath), name);

    private static string BuildEml(string from, string to, string subject, string body, bool isHtml, IReadOnlyList<ComposeAttachment> attachments, string id)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"From: {from}");
        sb.AppendLine($"To: {to}");
        sb.AppendLine($"Subject: {EncodeHeader(subject)}");
        sb.AppendLine($"Date: {DateTimeOffset.UtcNow:R}");
        sb.AppendLine($"Message-Id: <{id}@gh.mailserver>");
        sb.AppendLine("MIME-Version: 1.0");

        if (attachments.Count == 0)
        {
            sb.AppendLine($"Content-Type: {(isHtml ? "text/html" : "text/plain")}; charset=utf-8");
            sb.AppendLine("Content-Transfer-Encoding: 8bit");
            sb.AppendLine();
            sb.Append(isHtml ? body : body.Replace("\n", "\r\n"));
            return sb.ToString();
        }

        var boundary = "----=_GHMail_" + Guid.NewGuid().ToString("N");
        sb.AppendLine($"Content-Type: multipart/mixed; boundary=\"{boundary}\"");
        sb.AppendLine();
        sb.AppendLine($"--{boundary}");
        sb.AppendLine($"Content-Type: {(isHtml ? "text/html" : "text/plain")}; charset=utf-8");
        sb.AppendLine("Content-Transfer-Encoding: 8bit");
        sb.AppendLine();
        sb.AppendLine(isHtml ? body : body.Replace("\n", "\r\n"));

        foreach (var attachment in attachments)
        {
            sb.AppendLine($"--{boundary}");
            sb.AppendLine($"Content-Type: {attachment.ContentType}; name=\"{EscapeHeaderValue(attachment.FileName)}\"");
            sb.AppendLine("Content-Transfer-Encoding: base64");
            sb.AppendLine($"Content-Disposition: attachment; filename=\"{EscapeHeaderValue(attachment.FileName)}\"");
            sb.AppendLine();
            sb.AppendLine(ToBase64Mime(attachment.Content));
        }

        sb.AppendLine($"--{boundary}--");
        return sb.ToString();
    }

    private static string EncodeHeader(string value) => string.IsNullOrWhiteSpace(value) ? "" : $"=?utf-8?B?{Convert.ToBase64String(Encoding.UTF8.GetBytes(value))}?=";
    private static string EscapeHeaderValue(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");
    private static string ToBase64Mime(byte[] data) => string.Join("\r\n", Convert.ToBase64String(data).Chunk(76).Select(chars => new string(chars)));
}

public sealed class OutboundQueueWorker(OutboundQueueService queue, IOptions<WebMailOptions> options, ILogger<OutboundQueueWorker> logger, WebhookService hooks, MailStoreWebService mail, DomainService domains) : BackgroundService
{
    private readonly WebMailOptions _options = options.Value;
    private readonly SemaphoreSlim _parallel = new(Math.Max(1, options.Value.OutboundParallelism));
    private DateTimeOffset _windowStart = DateTimeOffset.UtcNow;
    private int _sentInWindow;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Directory.CreateDirectory(Path.GetFullPath(_options.QueuePath));

        while (!stoppingToken.IsCancellationRequested)
        {
            if (!_options.OutboundEnabled)
            {
                await Task.Delay(3000, stoppingToken);
                continue;
            }

            var files = queue.TakePending(_options.OutboundParallelism);
            if (files.Count == 0)
            {
                await Task.Delay(1000, stoppingToken);
                continue;
            }

            foreach (var file in files)
            {
                await _parallel.WaitAsync(stoppingToken);
                _ = Task.Run(async () =>
                {
                    try { await ProcessAsync(file, stoppingToken); }
                    finally { _parallel.Release(); }
                }, stoppingToken);
            }
        }
    }

    private async Task ProcessAsync(string path, CancellationToken ct)
    {
        var item = queue.Read(path);
        if (item.NextAttemptUtc > DateTimeOffset.UtcNow)
        {
            queue.RetryLater(path, item);
            return;
        }

        await RateLimitAsync(ct);
        item.Attempts++;

        try
        {
            if (IsLocalRecipient(item.Recipient))
            {
                await mail.StoreIncomingAsync(item.Recipient, item.Eml, ct);
                await mail.StoreMessageAsync(item.From, "Sent", item.Eml, isRead: true, ct);
                queue.MarkSent(path, item);
                hooks.Publish("message.delivered.local", new { item.Id, item.From, item.Recipient, item.Subject, item.Attempts });
                logger.LogInformation("Queue item delivered locally: {Recipient}", item.Recipient);
                return;
            }

            if (string.IsNullOrWhiteSpace(_options.RelayHost))
                throw new InvalidOperationException("Outbound delivery disabled: set WebMail:RelayHost in appsettings.json.");

            await RelaySmtpClient.SendAsync(_options, item, ct);
            await mail.StoreMessageAsync(item.From, "Sent", item.Eml, isRead: true, ct);
            queue.MarkSent(path, item);
            hooks.Publish("queue.sent", new { item.Id, item.From, item.Recipient, item.Subject, item.Attempts });
            logger.LogInformation("Queue item sent: {Recipient}", item.Recipient);
        }
        catch (Exception ex)
        {
            item.LastError = ex.Message;
            if (item.Attempts >= Math.Max(1, _options.MaxDeliveryAttempts))
            {
                queue.MarkFailed(path, item);
                hooks.Publish("queue.failed", new { item.Id, item.From, item.Recipient, item.Subject, item.Attempts, item.LastError });
            }
            else
            {
                queue.RetryLater(path, item);
                hooks.Publish("queue.retry", new { item.Id, item.From, item.Recipient, item.Subject, item.Attempts, item.NextAttemptUtc, item.LastError });
            }
            logger.LogWarning(ex, "Queue delivery failed: {Recipient}", item.Recipient);
        }
    }

    private bool IsLocalRecipient(string recipient)
    {
        var at = recipient.LastIndexOf('@');
        if (at < 0 || at == recipient.Length - 1) return false;
        var domain = recipient[(at + 1)..].Trim().Trim('>');
        if (domains.IsLocalDomain(domain)) return true;
        if (domain.Equals(_options.DefaultDomain, StringComparison.OrdinalIgnoreCase)) return true;
        return _options.LocalDomains.Any(x => x.Equals(domain, StringComparison.OrdinalIgnoreCase));
    }

    private async Task RateLimitAsync(CancellationToken ct)
    {
        if ((DateTimeOffset.UtcNow - _windowStart).TotalMinutes >= 1)
        {
            _windowStart = DateTimeOffset.UtcNow;
            _sentInWindow = 0;
        }

        if (_sentInWindow >= Math.Max(1, _options.OutboundMessagesPerMinute))
        {
            var delay = _windowStart.AddMinutes(1) - DateTimeOffset.UtcNow;
            if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
            _windowStart = DateTimeOffset.UtcNow;
            _sentInWindow = 0;
        }

        _sentInWindow++;
    }
}

internal static class RelaySmtpClient
{
    public static async Task SendAsync(WebMailOptions options, QueueItem item, CancellationToken ct)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(options.RelayHost!, options.RelayPort, ct);

        await using var network = tcp.GetStream();
        Stream stream = network;

        using (var initialReader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true))
        await using (var initialWriter = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true })
        {
            await ExpectAsync(initialReader, 220, ct);
            await CommandAsync(initialWriter, initialReader, $"EHLO {options.HeloName}", 250, ct);

            if (options.UseStartTls)
            {
                await CommandAsync(initialWriter, initialReader, "STARTTLS", 220, ct);
            }
            else
            {
                await SendMailCommandsAsync(initialWriter, initialReader, options, item, ct);
                return;
            }
        }

        var ssl = new SslStream(network, leaveInnerStreamOpen: false, (_, _, _, _) => true);
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = options.RelayHost!,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck
        }, ct);
        stream = ssl;

        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: false);
        await using var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: false) { NewLine = "\r\n", AutoFlush = true };
        await CommandAsync(writer, reader, $"EHLO {options.HeloName}", 250, ct);
        await SendMailCommandsAsync(writer, reader, options, item, ct);
    }

    private static async Task SendMailCommandsAsync(StreamWriter writer, StreamReader reader, WebMailOptions options, QueueItem item, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(options.RelayUser))
        {
            await CommandAsync(writer, reader, "AUTH LOGIN", 334, ct);
            await CommandAsync(writer, reader, Convert.ToBase64String(Encoding.UTF8.GetBytes(options.RelayUser)), 334, ct);
            await CommandAsync(writer, reader, Convert.ToBase64String(Encoding.UTF8.GetBytes(options.RelayPassword ?? "")), 235, ct);
        }

        await CommandAsync(writer, reader, $"MAIL FROM:<{item.From}>", 250, ct);
        await CommandAsync(writer, reader, $"RCPT TO:<{item.Recipient}>", 250, ct);
        await CommandAsync(writer, reader, "DATA", 354, ct);
        await writer.WriteLineAsync(DotStuff(item.Eml).AsMemory(), ct);
        await CommandAsync(writer, reader, ".", 250, ct);
        await CommandAsync(writer, reader, "QUIT", 221, ct, allowAny: true);
    }

    private static async Task CommandAsync(StreamWriter writer, StreamReader reader, string command, int expected, CancellationToken ct, bool allowAny = false)
    {
        await writer.WriteLineAsync(command.AsMemory(), ct);
        await writer.FlushAsync(ct);
        if (!allowAny) await ExpectAsync(reader, expected, ct);
        else await ReadResponseAsync(reader, ct);
    }

    private static async Task ExpectAsync(StreamReader reader, int expected, CancellationToken ct)
    {
        var response = await ReadResponseAsync(reader, ct);
        if (!response.StartsWith(expected.ToString(), StringComparison.Ordinal))
            throw new InvalidOperationException(response);
    }

    private static async Task<string> ReadResponseAsync(StreamReader reader, CancellationToken ct)
    {
        var sb = new StringBuilder();
        while (true)
        {
            var line = await reader.ReadLineAsync(ct) ?? "";
            sb.AppendLine(line);
            if (line.Length < 4 || line[3] != '-') break;
        }
        return sb.ToString().Trim();
    }

    private static string DotStuff(string eml)
    {
        var normalized = eml.Replace("\r\n", "\n").Replace("\r", "\n");
        return string.Join("\r\n", normalized.Split('\n').Select(line => line.StartsWith('.') ? "." + line : line));
    }
}
