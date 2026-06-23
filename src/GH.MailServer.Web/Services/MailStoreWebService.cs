using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.Options;

namespace GH.MailServer.Web.Services;

public sealed class MailStoreWebService(IOptions<WebMailOptions> options, DomainService domains)
{
    private readonly WebMailOptions _options = options.Value;
    private readonly DomainService _domains = domains;

    public IReadOnlyList<MailRow> List(string email, string mailbox, string? search = null)
    {
        EnsureMailbox(email);
        var folder = GetFolder(email, mailbox);
        if (!Directory.Exists(folder)) return [];

        var rows = Directory.EnumerateFiles(folder, "*.eml")
            .OrderByDescending(File.GetCreationTimeUtc)
            .Select((path, i) => BuildRow(path, i + 1, mailbox))
            .Where(x => string.IsNullOrWhiteSpace(search) ||
                        x.Subject.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                        x.From.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                        x.To.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                        x.Snippet.Contains(search, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return rows;
    }

    public IReadOnlyList<MailThreadRow> ListThreads(string email, string mailbox, string? search = null)
    {
        return List(email, mailbox, search)
            .GroupBy(x => string.IsNullOrWhiteSpace(x.ThreadId) ? x.FileName : x.ThreadId, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var ordered = g.OrderByDescending(x => x.Date).ToList();
                var head = ordered[0];
                return new MailThreadRow(
                    head.No,
                    head.FileName,
                    head.Mailbox,
                    head.From,
                    head.To,
                    head.Subject,
                    head.Date,
                    ordered.Sum(x => x.Size),
                    ordered.Any(x => x.HasAttachments),
                    ordered.All(x => x.IsRead),
                    ordered.Any(x => x.IsStarred),
                    head.Snippet,
                    head.ThreadId,
                    ordered.Count,
                    ordered.Count(x => !x.IsRead));
            })
            .OrderByDescending(x => x.Date)
            .ToList();
    }

    public MailMessageView? Read(string email, string mailbox, string file)
    {
        var path = Path.Combine(GetFolder(email, mailbox), SafeFile(file));
        if (!File.Exists(path)) return null;

        MarkAsRead(email, mailbox, file, true);
        var raw = File.ReadAllText(path, Encoding.UTF8);
        var headersRaw = raw.Replace("\r\n", "\n").Split("\n\n", 2, StringSplitOptions.None)[0];
        var headers = ParseHeaders(headersRaw);
        var parsed = ParseBodyAndAttachments(raw, path, headers);

        var meta = LoadMeta(path);
        var date = meta.CreatedUtc == default ? File.GetCreationTime(path) : meta.CreatedUtc.LocalDateTime;

        return new MailMessageView(
            Path.GetFileName(path),
            Header(headers, "From"),
            Header(headers, "To"),
            DecodeHeader(Header(headers, "Subject")),
            date,
            parsed.Body,
            parsed.IsHtml,
            parsed.Attachments,
            raw,
            Header(headers, "Message-Id"),
            Header(headers, "In-Reply-To"),
            Header(headers, "References"),
            GetThreadId(headers, DecodeHeader(Header(headers, "Subject"))));
    }

    public Stream? OpenAttachment(string email, string mailbox, string file, string attachmentFile)
    {
        var emlPath = Path.Combine(GetFolder(email, mailbox), SafeFile(file));
        if (!File.Exists(emlPath)) return null;
        var attachmentRoot = GetAttachmentFolder(emlPath);
        var path = Path.Combine(attachmentRoot, SafeFile(attachmentFile));
        return File.Exists(path) ? File.OpenRead(path) : null;
    }

    public void Delete(string email, string mailbox, string file)
    {
        if (mailbox.Equals("Trash", StringComparison.OrdinalIgnoreCase))
        {
            DeletePermanent(email, mailbox, file);
            return;
        }

        Move(email, mailbox, file, "Trash");
    }

    public void DeletePermanent(string email, string mailbox, string file)
    {
        var source = Path.Combine(GetFolder(email, mailbox), SafeFile(file));
        if (!File.Exists(source)) return;

        var attachments = GetAttachmentFolder(source);
        var meta = GetMetaPath(source);
        File.Delete(source);
        if (File.Exists(meta)) File.Delete(meta);
        if (Directory.Exists(attachments)) Directory.Delete(attachments, recursive: true);
    }

    public string SaveSent(string from, string to, string subject, string body, bool isHtml, IReadOnlyList<ComposeAttachment> attachments)
    {
        var folder = GetFolder(from, "Sent");
        Directory.CreateDirectory(folder);

        var id = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "-" + Guid.NewGuid().ToString("N")[..8];
        var path = Path.Combine(folder, id + ".eml");
        var eml = BuildEml(from, to, subject, body, isHtml, attachments, id);
        File.WriteAllText(path, eml, Encoding.UTF8);
        SaveMeta(path, CreateMeta(path, isRead: true));

        if (attachments.Count > 0)
        {
            var attachmentRoot = GetAttachmentFolder(path);
            Directory.CreateDirectory(attachmentRoot);
            foreach (var file in attachments)
            {
                File.WriteAllBytes(Path.Combine(attachmentRoot, file.SafeStoredName), file.Content);
            }
        }

        return path;
    }


    public IReadOnlyList<string> ListFolders(string email)
    {
        var root = Path.Combine(Path.GetFullPath(_options.StorePath), SafeName(email));
        if (!Directory.Exists(root)) return ["Inbox", "Sent", "Drafts", "Spam", "Trash"];

        var folders = Directory.EnumerateDirectories(root)
            .Select(Path.GetFileName)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Cast<string>()
            .OrderBy(x => x.Equals("Inbox", StringComparison.OrdinalIgnoreCase) ? 0 :
                          x.Equals("Sent", StringComparison.OrdinalIgnoreCase) ? 1 :
                          x.Equals("Trash", StringComparison.OrdinalIgnoreCase) ? 99 : 10)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var name in DefaultFolders)
            if (!folders.Contains(name, StringComparer.OrdinalIgnoreCase)) folders.Add(name);

        return folders;
    }

    public void Move(string email, string sourceMailbox, string file, string targetMailbox)
    {
        if (string.IsNullOrWhiteSpace(targetMailbox)) return;
        var source = Path.Combine(GetFolder(email, sourceMailbox), SafeFile(file));
        if (!File.Exists(source)) return;

        var target = GetFolder(email, targetMailbox);
        Directory.CreateDirectory(target);
        var dest = Path.Combine(target, Path.GetFileName(source));
        if (File.Exists(dest))
        {
            dest = Path.Combine(target, Path.GetFileNameWithoutExtension(source) + "-" + Guid.NewGuid().ToString("N")[..6] + Path.GetExtension(source));
        }

        var sourceFiles = GetAttachmentFolder(source);
        var destFiles = GetAttachmentFolder(dest);
        var sourceMeta = GetMetaPath(source);
        var destMeta = GetMetaPath(dest);
        File.Move(source, dest);
        if (File.Exists(sourceMeta))
        {
            if (File.Exists(destMeta)) File.Delete(destMeta);
            File.Move(sourceMeta, destMeta);
        }
        if (Directory.Exists(sourceFiles))
        {
            if (Directory.Exists(destFiles)) Directory.Delete(destFiles, recursive: true);
            Directory.Move(sourceFiles, destFiles);
        }
    }

    public string SaveDraft(string from, string to, string subject, string body, bool isHtml, IReadOnlyList<ComposeAttachment> attachments)
    {
        var folder = GetFolder(from, "Drafts");
        Directory.CreateDirectory(folder);

        var id = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "-" + Guid.NewGuid().ToString("N")[..8];
        var path = Path.Combine(folder, id + ".eml");
        var eml = BuildEml(from, to, subject, body, isHtml, attachments, id);
        File.WriteAllText(path, eml, Encoding.UTF8);
        SaveMeta(path, CreateMeta(path, isRead: true));

        if (attachments.Count > 0)
        {
            var attachmentRoot = GetAttachmentFolder(path);
            Directory.CreateDirectory(attachmentRoot);
            foreach (var file in attachments)
                File.WriteAllBytes(Path.Combine(attachmentRoot, file.SafeStoredName), file.Content);
        }

        return path;
    }

    public string SaveReplyDraft(string from, string to, string subject, string body, bool isHtml, IReadOnlyList<ComposeAttachment> attachments, string? threadId, string? inReplyTo, string? references)
    {
        var folder = GetFolder(from, "Drafts");
        Directory.CreateDirectory(folder);

        var id = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "-" + Guid.NewGuid().ToString("N")[..8];
        var path = Path.Combine(folder, id + ".eml");
        var eml = BuildEml(from, to, subject, body, isHtml, attachments, id, threadId, inReplyTo, references);
        File.WriteAllText(path, eml, Encoding.UTF8);
        SaveMeta(path, CreateMeta(path, isRead: true));
        return path;
    }

    public Task<string> StoreIncomingAsync(string recipientEmail, string rawEml, CancellationToken ct = default)
    {
        var resolved = _domains.ResolveRecipient(recipientEmail);
        return StoreMessageAsync(resolved, "Inbox", rawEml, isRead: false, ct);
    }

    public async Task<string> StoreMessageAsync(string email, string mailbox, string rawEml, bool isRead, CancellationToken ct = default)
    {
        EnsureMailbox(email);
        var folder = GetFolder(email, mailbox);
        Directory.CreateDirectory(folder);

        var id = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "-" + Guid.NewGuid().ToString("N")[..8];
        var path = Path.Combine(folder, id + ".eml");
        await File.WriteAllTextAsync(path, rawEml, Encoding.UTF8, ct);
        SaveMeta(path, CreateMeta(path, isRead));
        return path;
    }

    public async Task<string> StoreIncomingAsync(string from, string to, string subject, string body, bool isHtml, IReadOnlyList<ComposeAttachment> attachments, CancellationToken ct = default)
    {
        var id = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "-" + Guid.NewGuid().ToString("N")[..8];
        var eml = BuildEml(from, to, subject, body, isHtml, attachments, id);
        var path = await StoreIncomingAsync(to, eml, ct);

        if (attachments.Count > 0)
        {
            var attachmentRoot = GetAttachmentFolder(path);
            Directory.CreateDirectory(attachmentRoot);
            foreach (var file in attachments)
                await File.WriteAllBytesAsync(Path.Combine(attachmentRoot, file.SafeStoredName), file.Content, ct);
        }

        return path;
    }

    public void MarkAsRead(string email, string mailbox, string file, bool isRead = true)
    {
        var path = Path.Combine(GetFolder(email, mailbox), SafeFile(file));
        if (!File.Exists(path)) return;
        var meta = LoadMeta(path);
        meta.IsRead = isRead;
        SaveMeta(path, meta);
    }

    public bool ToggleStar(string email, string mailbox, string file)
    {
        var path = Path.Combine(GetFolder(email, mailbox), SafeFile(file));
        if (!File.Exists(path)) return false;
        var meta = LoadMeta(path);
        meta.IsStarred = !meta.IsStarred;
        SaveMeta(path, meta);
        return meta.IsStarred;
    }

    public void SetStarred(string email, string mailbox, string file, bool isStarred)
    {
        var path = Path.Combine(GetFolder(email, mailbox), SafeFile(file));
        if (!File.Exists(path)) return;
        var meta = LoadMeta(path);
        meta.IsStarred = isStarred;
        SaveMeta(path, meta);
    }

    public IReadOnlyDictionary<string, int> FolderCounters(string email)
    {
        EnsureMailbox(email);
        return ListFolders(email).ToDictionary(folder => folder, folder => List(email, folder).Count(x => !x.IsRead), StringComparer.OrdinalIgnoreCase);
    }

    public static string BuildEml(string from, string to, string subject, string body, bool isHtml, IReadOnlyList<ComposeAttachment> attachments, string id, string? threadId = null, string? inReplyTo = null, string? references = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"From: {from}");
        sb.AppendLine($"To: {to}");
        sb.AppendLine($"Subject: {EncodeHeader(subject)}");
        sb.AppendLine($"Date: {DateTimeOffset.UtcNow:R}");
        var messageId = $"<{id}@gh.mailserver>";
        var normalizedSubject = NormalizeSubject(subject);
        var actualThreadId = string.IsNullOrWhiteSpace(threadId) ? BuildSubjectThreadId(normalizedSubject) : threadId.Trim();
        sb.AppendLine($"Message-Id: {messageId}");
        if (!string.IsNullOrWhiteSpace(inReplyTo)) sb.AppendLine($"In-Reply-To: {inReplyTo.Trim()}");
        if (!string.IsNullOrWhiteSpace(references)) sb.AppendLine($"References: {references.Trim()}");
        sb.AppendLine($"X-Thread-Id: {actualThreadId}");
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

    public async Task<IReadOnlyList<ComposeAttachment>> ReadBrowserFilesAsync(IReadOnlyList<IBrowserFile> files, long maxFileBytes = 10 * 1024 * 1024)
    {
        var result = new List<ComposeAttachment>();
        foreach (var file in files)
        {
            await using var stream = file.OpenReadStream(maxFileBytes);
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            result.Add(new ComposeAttachment(file.Name, string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType, ms.ToArray()));
        }
        return result;
    }

    private MailRow BuildRow(string path, int index, string mailbox)
    {
        var text = File.ReadAllText(path, Encoding.UTF8);
        var headerPart = text.Replace("\r\n", "\n").Split("\n\n", 2)[0];
        var headers = ParseHeaders(headerPart);
        var meta = LoadMeta(path);
        var hasAttachments = Directory.Exists(GetAttachmentFolder(path)) && Directory.EnumerateFiles(GetAttachmentFolder(path)).Any();
        var parsed = ParseBodyAndAttachments(text, path, headers);
        var snippet = StripHtml(parsed.Body).Replace("\r", " ").Replace("\n", " ").Trim();
        if (snippet.Length > 180) snippet = snippet[..180] + "…";
        var date = meta.CreatedUtc == default ? File.GetCreationTime(path) : meta.CreatedUtc.LocalDateTime;
        var subject = DecodeHeader(Header(headers, "Subject"));
        var messageId = Header(headers, "Message-Id");
        var inReplyTo = Header(headers, "In-Reply-To");
        var references = Header(headers, "References");
        var threadId = GetThreadId(headers, subject);
        if (string.IsNullOrWhiteSpace(meta.MessageId) || string.IsNullOrWhiteSpace(meta.ThreadId))
        {
            meta.MessageId = messageId;
            meta.InReplyTo = inReplyTo;
            meta.References = references;
            meta.ThreadId = threadId;
            meta.NormalizedSubject = NormalizeSubject(subject);
            SaveMeta(path, meta);
        }
        return new MailRow(index, Path.GetFileName(path), mailbox, Header(headers, "From"), Header(headers, "To"), subject, date, new FileInfo(path).Length, hasAttachments, meta.IsRead, meta.IsStarred, snippet, threadId, messageId, inReplyTo, references);
    }

    private static ParsedMessage ParseBodyAndAttachments(string raw, string emlPath, Dictionary<string, string> headers)
    {
        var normalized = raw.Replace("\r\n", "\n");
        var parts = normalized.Split("\n\n", 2, StringSplitOptions.None);
        var contentType = Header(headers, "Content-Type");
        var isHtml = contentType.Contains("text/html", StringComparison.OrdinalIgnoreCase);
        var body = parts.Length > 1 ? parts[1] : normalized;

        if (contentType.Contains("multipart/", StringComparison.OrdinalIgnoreCase))
        {
            var boundary = ExtractBoundary(contentType);
            if (!string.IsNullOrWhiteSpace(boundary))
            {
                body = ExtractFirstTextPart(normalized, boundary, out isHtml);
            }
        }

        var attachments = new List<AttachmentRow>();
        var attachmentRoot = GetAttachmentFolder(emlPath);
        if (Directory.Exists(attachmentRoot))
        {
            foreach (var path in Directory.EnumerateFiles(attachmentRoot).OrderBy(Path.GetFileName))
            {
                attachments.Add(new AttachmentRow(Path.GetFileName(path), Path.GetFileName(path), new FileInfo(path).Length, GuessContentType(path)));
            }
        }

        return new ParsedMessage(body.Trim(), isHtml, attachments);
    }

    private static string ExtractFirstTextPart(string normalized, string boundary, out bool isHtml)
    {
        isHtml = false;
        var marker = "--" + boundary;
        foreach (var part in normalized.Split(marker, StringSplitOptions.RemoveEmptyEntries))
        {
            var chunk = part.Trim('\n', '\r', '-');
            if (string.IsNullOrWhiteSpace(chunk)) continue;
            var sections = chunk.Split("\n\n", 2, StringSplitOptions.None);
            if (sections.Length < 2) continue;
            var headers = ParseHeaders(sections[0]);
            var ct = Header(headers, "Content-Type");
            var cd = Header(headers, "Content-Disposition");
            if (cd.Contains("attachment", StringComparison.OrdinalIgnoreCase)) continue;
            if (ct.Contains("text/html", StringComparison.OrdinalIgnoreCase)) { isHtml = true; return sections[1].Trim(); }
            if (ct.Contains("text/plain", StringComparison.OrdinalIgnoreCase)) { isHtml = false; return sections[1].Trim(); }
        }
        return "";
    }

    public void EnsureMailbox(string email)
    {
        var root = Path.Combine(Path.GetFullPath(_options.StorePath), SafeName(email));
        foreach (var folder in DefaultFolders)
            Directory.CreateDirectory(Path.Combine(root, folder));

        SeedDemoMessages(email, root);
    }

    

private void SeedDemoMessages(string email, string root)
{
    var inbox = Path.Combine(root, "Inbox");
    Directory.CreateDirectory(inbox);

    // Важно: сидер НЕ должен вызывать StoreMessageAsync/StoreIncomingAsync,
    // потому что они снова вызывают EnsureMailbox(), а это даёт рекурсию и StackOverflow.
    if (Directory.EnumerateFiles(inbox, "*.eml").Any()) return;

    var demo = new[]
    {
        ("welcome@ghmail.local", "Добро пожаловать в GH Почту", "Ящик создан и готов к работе. Это первое тестовое письмо."),
        ("security@ghmail.local", "Новое устройство вошло в аккаунт", "Зафиксирован тестовый вход с нового устройства."),
        ("billing@ghmail.local", "Квитанция об оплате", "Демо-квитанция для проверки отображения служебных писем."),
        ("calendar@ghmail.local", "Приглашение на встречу", "Тестовое приглашение: синхронизация календаря GH Почты."),
        ("support@ghmail.local", "Ваш тикет обновлён", "Статус обращения изменён. Проверьте детали в панели поддержки."),
        ("noreply@github.local", "Code review requested", "Поступил запрос на code review по ветке Stage 14."),
        ("friend@local.test", "Привет! Как дела?", "Проверяем обычную переписку между пользователями."),
        ("alerts@bank.local", "Подозрительная активность", "Демо-alert для проверки важных уведомлений."),
        ("promo@shop.local", "Скидки недели", "Промо-письмо для проверки фильтров и спама."),
        ("domain@ghmail.local", "Подтвердите домен", "Добавьте DNS-записи и подтвердите владение доменом.")
    };

    var baseDate = DateTimeOffset.UtcNow;
    for (var i = 0; i < demo.Length; i++)
    {
        var item = demo[i];
        var id = "seed-" + (i + 1).ToString("00") + "-" + Guid.NewGuid().ToString("N")[..8];
        var path = Path.Combine(inbox, id + ".eml");
        var eml = BuildEml(item.Item1, email, item.Item2, item.Item3, false, [], id);
        File.WriteAllText(path, eml, Encoding.UTF8);

        SaveMeta(path, new MailMessageMeta
        {
            CreatedUtc = baseDate.AddMinutes(-i * 17),
            IsRead = i >= 5,
            IsStarred = i is 0 or 7
        });
    }
}
private static readonly string[] DefaultFolders = ["Inbox", "Sent", "Drafts", "Spam", "Trash"];

    private static MailMessageMeta LoadMeta(string emlPath)
    {
        var path = GetMetaPath(emlPath);
        if (!File.Exists(path))
            return new MailMessageMeta { CreatedUtc = File.Exists(emlPath) ? File.GetCreationTimeUtc(emlPath) : DateTimeOffset.UtcNow };

        try
        {
            return JsonSerializer.Deserialize<MailMessageMeta>(File.ReadAllText(path), JsonOptions.Default)
                   ?? new MailMessageMeta { CreatedUtc = File.GetCreationTimeUtc(emlPath) };
        }
        catch
        {
            return new MailMessageMeta { CreatedUtc = File.GetCreationTimeUtc(emlPath) };
        }
    }

    private static void SaveMeta(string emlPath, MailMessageMeta meta)
    {
        if (meta.CreatedUtc == default) meta.CreatedUtc = DateTimeOffset.UtcNow;
        File.WriteAllText(GetMetaPath(emlPath), JsonSerializer.Serialize(meta, JsonOptions.Default), Encoding.UTF8);
    }

    private static string GetMetaPath(string emlPath) => emlPath + ".meta.json";

    private string GetFolder(string email, string mailbox) => Path.Combine(Path.GetFullPath(_options.StorePath), SafeName(email), SafeName(mailbox.Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? "Inbox" : mailbox));
    private static string GetAttachmentFolder(string emlPath) => Path.Combine(Path.GetDirectoryName(emlPath)!, Path.GetFileNameWithoutExtension(emlPath) + ".files");
    private static string SafeFile(string file) => Path.GetFileName(file);
    private static string SafeName(string value) => new string(value.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch).ToArray()).Replace('@', '_');

    private static Dictionary<string, string> ParseHeaders(string raw)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? currentName = null;
        foreach (var line in raw.Split('\n'))
        {
            if ((line.StartsWith(' ') || line.StartsWith('\t')) && currentName is not null)
            {
                result[currentName] += " " + line.Trim();
                continue;
            }
            var i = line.IndexOf(':');
            if (i > 0)
            {
                currentName = line[..i].Trim();
                result[currentName] = line[(i + 1)..].Trim();
            }
        }
        return result;
    }

    private static string Header(Dictionary<string, string> headers, string name) => headers.TryGetValue(name, out var v) ? v : "";
    private static string EncodeHeader(string value) => string.IsNullOrWhiteSpace(value) ? "" : $"=?utf-8?B?{Convert.ToBase64String(Encoding.UTF8.GetBytes(value))}?=";
    private static string EscapeHeaderValue(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");
    private static string ToBase64Mime(byte[] data) => string.Join("\r\n", Convert.ToBase64String(data).Chunk(76).Select(chars => new string(chars)));

    private static string DecodeHeader(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        const string prefix = "=?utf-8?B?";
        const string suffix = "?=";
        if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && value.EndsWith(suffix, StringComparison.Ordinal))
        {
            try
            {
                var base64 = value[prefix.Length..^suffix.Length];
                return Encoding.UTF8.GetString(Convert.FromBase64String(base64));
            }
            catch { return value; }
        }
        return value;
    }

    private static string StripHtml(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var text = System.Text.RegularExpressions.Regex.Replace(value, "<[^>]+>", " ");
        return WebUtility.HtmlDecode(text);
    }

    private static string ExtractBoundary(string contentType)
    {
        var marker = "boundary=";
        var idx = contentType.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return "";
        var value = contentType[(idx + marker.Length)..].Trim();
        if (value.StartsWith('"'))
        {
            var end = value.IndexOf('"', 1);
            return end > 1 ? value[1..end] : value.Trim('"');
        }
        var semi = value.IndexOf(';');
        return (semi > 0 ? value[..semi] : value).Trim();
    }

    private static MailMessageMeta CreateMeta(string emlPath, bool isRead)
    {
        var text = File.Exists(emlPath) ? File.ReadAllText(emlPath, Encoding.UTF8) : "";
        var headerPart = text.Replace("\r\n", "\n").Split("\n\n", 2)[0];
        var headers = ParseHeaders(headerPart);
        var subject = DecodeHeader(Header(headers, "Subject"));
        return new MailMessageMeta
        {
            IsRead = isRead,
            IsStarred = false,
            CreatedUtc = DateTimeOffset.UtcNow,
            MessageId = Header(headers, "Message-Id"),
            InReplyTo = Header(headers, "In-Reply-To"),
            References = Header(headers, "References"),
            ThreadId = GetThreadId(headers, subject),
            NormalizedSubject = NormalizeSubject(subject)
        };
    }

    private static string GetThreadId(Dictionary<string, string> headers, string subject)
    {
        var explicitThread = Header(headers, "X-Thread-Id");
        if (!string.IsNullOrWhiteSpace(explicitThread)) return explicitThread.Trim();

        var references = Header(headers, "References");
        if (!string.IsNullOrWhiteSpace(references))
        {
            var first = references.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(first)) return "ref:" + first.Trim('<', '>');
        }

        var inReplyTo = Header(headers, "In-Reply-To");
        if (!string.IsNullOrWhiteSpace(inReplyTo)) return "ref:" + inReplyTo.Trim('<', '>');

        return BuildSubjectThreadId(NormalizeSubject(subject));
    }

    public static string NormalizeSubject(string subject)
    {
        var value = subject?.Trim() ?? "";
        while (value.StartsWith("Re:", StringComparison.OrdinalIgnoreCase) || value.StartsWith("Fwd:", StringComparison.OrdinalIgnoreCase) || value.StartsWith("Fw:", StringComparison.OrdinalIgnoreCase))
        {
            var colon = value.IndexOf(':');
            value = colon >= 0 ? value[(colon + 1)..].Trim() : value;
        }
        return string.IsNullOrWhiteSpace(value) ? "(без темы)" : value;
    }

    private static string BuildSubjectThreadId(string normalizedSubject)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(normalizedSubject.ToLowerInvariant()));
        return "subj:" + Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }

    private static string GuessContentType(string path)
    {
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".txt" => "text/plain",
            ".html" or ".htm" => "text/html",
            ".pdf" => "application/pdf",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".zip" => "application/zip",
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            _ => "application/octet-stream"
        };
    }
}

public sealed record MailRow(int No, string FileName, string Mailbox, string From, string To, string Subject, DateTime Date, long Size, bool HasAttachments, bool IsRead, bool IsStarred, string Snippet, string ThreadId, string MessageId, string InReplyTo, string References);
public sealed record MailThreadRow(int No, string FileName, string Mailbox, string From, string To, string Subject, DateTime Date, long Size, bool HasAttachments, bool IsRead, bool IsStarred, string Snippet, string ThreadId, int MessageCount, int UnreadCount);
public sealed record MailMessageView(string FileName, string From, string To, string Subject, DateTime Date, string Body, bool IsHtml, IReadOnlyList<AttachmentRow> Attachments, string Raw, string MessageId, string InReplyTo, string References, string ThreadId);
public sealed record AttachmentRow(string FileName, string StoredName, long Size, string ContentType);
public sealed record ComposeAttachment(string FileName, string ContentType, byte[] Content)
{
    public string SafeStoredName => string.Join("_", FileName.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries)).Replace('@', '_');
    public long Size => Content.LongLength;
}
internal sealed record ParsedMessage(string Body, bool IsHtml, IReadOnlyList<AttachmentRow> Attachments);
public sealed class MailMessageMeta
{
    public bool IsRead { get; set; }
    public bool IsStarred { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public string MessageId { get; set; } = "";
    public string InReplyTo { get; set; } = "";
    public string References { get; set; } = "";
    public string ThreadId { get; set; } = "";
    public string NormalizedSubject { get; set; } = "";
}
