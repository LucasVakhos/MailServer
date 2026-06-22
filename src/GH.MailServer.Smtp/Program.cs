using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GH.MailServer.Smtp;

internal static class Program
{
    private static async Task Main(string[] args)
    {
        var options = AppConfig.Load();

        if (args.Length > 0 && int.TryParse(args[0], out var cliPort))
            options.MailServer.Port = cliPort;

        options.NormalizePaths();
        Directory.CreateDirectory(options.MailServer.StorePath);
        Directory.CreateDirectory(options.MailServer.QueuePath);
        Directory.CreateDirectory(options.MailServer.CampaignsPath);
        Directory.CreateDirectory(options.MailServer.TemplatesPath);

        SeedFiles.Ensure(options);

        var userStore = new UserStore(options.MailServer.UsersPath, options.MailServer.AllowedDomains);
        var mailStore = new MailStore(options.MailServer.StorePath);
        var queueStore = new QueueStore(options.MailServer.QueuePath);
        var campaignService = new CampaignService(options, userStore, queueStore);
        var outboundWorker = new OutboundWorker(options, queueStore);
        var smtpServer = new SmtpServer(IPAddress.Parse(options.MailServer.ListenAddress), options, userStore, mailStore, queueStore);
        var imapServer = new ImapServer(IPAddress.Parse(options.MailServer.ListenAddress), options, userStore, mailStore);

        Console.WriteLine($"GH.MailServer SMTP started on {options.MailServer.ListenAddress}:{options.MailServer.Port}");
        Console.WriteLine($"GH.MailServer IMAP started on {options.MailServer.ListenAddress}:{options.MailServer.ImapPort}");
        Console.WriteLine($"Host name: {options.MailServer.HostName}");
        Console.WriteLine($"Allowed domains: {string.Join(", ", options.MailServer.AllowedDomains)}");
        Console.WriteLine($"Mail store: {options.MailServer.StorePath}");
        Console.WriteLine($"Queue: {options.MailServer.QueuePath}");
        Console.WriteLine();
        Console.WriteLine("Commands:");
        Console.WriteLine("  users                 - show local mailboxes");
        Console.WriteLine("  campaign sample       - create sample campaign files");
        Console.WriteLine("  campaign send sample  - enqueue sample campaign");
        Console.WriteLine("  queue                 - show queue counters");
        Console.WriteLine("  dkim init [domain]    - create RSA key for DKIM signing");
        Console.WriteLine("  dkim dns [domain]     - print DNS TXT record for DKIM public key");
        Console.WriteLine("  spf check <ip> <mail-from> [helo] - test SPF record");
        Console.WriteLine("  dmarc dns [domain]    - print DMARC DNS TXT record");
        Console.WriteLine("  bounce scan           - create bounce reports for failed queue items");
        Console.WriteLine("  quit                  - stop server");
        Console.WriteLine();

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        var tasks = new[]
        {
            smtpServer.RunAsync(cts.Token),
            imapServer.RunAsync(cts.Token),
            outboundWorker.RunAsync(cts.Token),
            CommandLoopAsync(cts, userStore, queueStore, campaignService)
        };

        await Task.WhenAny(tasks);
        cts.Cancel();
    }

    private static async Task CommandLoopAsync(CancellationTokenSource cts, UserStore userStore, QueueStore queueStore, CampaignService campaignService)
    {
        var options = AppConfig.Load();
        options.NormalizePaths();
        while (!cts.IsCancellationRequested)
        {
            var line = await Task.Run(static () => Console.ReadLine());
            if (line is null)
                continue;

            line = line.Trim();
            if (line.Equals("quit", StringComparison.OrdinalIgnoreCase) || line.Equals("exit", StringComparison.OrdinalIgnoreCase))
            {
                cts.Cancel();
                return;
            }
            if (line.Equals("users", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var user in userStore.Users)
                    Console.WriteLine($"  {user.Email} / role={user.Role} / enabled={user.Enabled}");
                continue;
            }
            if (line.Equals("campaign sample", StringComparison.OrdinalIgnoreCase))
            {
                campaignService.CreateSampleCampaign();
                Console.WriteLine("Sample campaign created.");
                continue;
            }
            if (line.Equals("campaign send sample", StringComparison.OrdinalIgnoreCase))
            {
                var count = await campaignService.EnqueueCampaignAsync("sample", CancellationToken.None);
                Console.WriteLine($"Campaign enqueued: {count} message(s).");
                continue;
            }
            if (line.Equals("queue", StringComparison.OrdinalIgnoreCase))
            {
                var counters = queueStore.GetCounters();
                Console.WriteLine($"Pending={counters.Pending}, Sent={counters.Sent}, Failed={counters.Failed}, Bounced={counters.Bounced}");
                continue;
            }
            if (line.StartsWith("dkim init", StringComparison.OrdinalIgnoreCase))
            {
                var domain = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(2) ?? options.MailServer.DkimDomain;
                DkimKeyStore.CreatePrivateKey(options.MailServer.DkimPrivateKeyPath);
                Console.WriteLine($"DKIM private key created: {options.MailServer.DkimPrivateKeyPath}");
                Console.WriteLine(DkimDnsRecordGenerator.BuildTxtRecord(options.MailServer.DkimPrivateKeyPath, domain, options.MailServer.DkimSelector));
                continue;
            }
            if (line.StartsWith("dkim dns", StringComparison.OrdinalIgnoreCase))
            {
                var domain = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(2) ?? options.MailServer.DkimDomain;
                Console.WriteLine(DkimDnsRecordGenerator.BuildTxtRecord(options.MailServer.DkimPrivateKeyPath, domain, options.MailServer.DkimSelector));
                continue;
            }
            if (line.StartsWith("spf check", StringComparison.OrdinalIgnoreCase))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 4) { Console.WriteLine("Usage: spf check <ip> <mail-from> [helo]"); continue; }
                var result = await SpfChecker.CheckAsync(parts[2], parts[3], parts.ElementAtOrDefault(4) ?? options.MailServer.HostName, CancellationToken.None);
                Console.WriteLine(result);
                continue;
            }
            if (line.StartsWith("dmarc dns", StringComparison.OrdinalIgnoreCase))
            {
                var domain = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(2) ?? options.MailServer.DkimDomain;
                Console.WriteLine(DmarcHelper.BuildDnsRecord(domain, options.MailServer.DmarcPolicy, options.MailServer.DmarcReportMailTo));
                continue;
            }
            if (line.Equals("bounce scan", StringComparison.OrdinalIgnoreCase))
            {
                var count = BounceProcessor.CreateBounceReports(options.MailServer);
                Console.WriteLine($"Bounce reports created: {count}");
                continue;
            }
            Console.WriteLine("Unknown command.");
        }
    }
}

internal sealed class AppConfig
{
    public MailServerOptions MailServer { get; set; } = new();

    public static AppConfig Load()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        if (!File.Exists(path))
            return new AppConfig();

        try
        {
            using var stream = File.OpenRead(path);
            var config = JsonSerializer.Deserialize<AppConfig>(stream, JsonOptions.Default);
            return config ?? new AppConfig();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Config load error: {ex.Message}");
            return new AppConfig();
        }
    }

    public void NormalizePaths()
    {
        MailServer.StorePath = Full(MailServer.StorePath);
        MailServer.QueuePath = Full(MailServer.QueuePath);
        MailServer.UsersPath = Full(MailServer.UsersPath);
        MailServer.CampaignsPath = Full(MailServer.CampaignsPath);
        MailServer.TemplatesPath = Full(MailServer.TemplatesPath);
        MailServer.SuppressionListPath = Full(MailServer.SuppressionListPath);
        MailServer.DkimPrivateKeyPath = Full(MailServer.DkimPrivateKeyPath);
    }

    private static string Full(string path) => Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(AppContext.BaseDirectory, path));
}

internal sealed class MailServerOptions
{
    public string HostName { get; set; } = "mail.local.test";
    public string ListenAddress { get; set; } = "0.0.0.0";
    public int Port { get; set; } = 2525;
    public int ImapPort { get; set; } = 1143;
    public string StorePath { get; set; } = "mailstore";
    public string QueuePath { get; set; } = "queue";
    public string UsersPath { get; set; } = "users.json";
    public string CampaignsPath { get; set; } = "campaigns";
    public string TemplatesPath { get; set; } = "templates";
    public string SuppressionListPath { get; set; } = "suppression.txt";
    public long MaxMessageSizeBytes { get; set; } = 10 * 1024 * 1024;
    public List<string> AllowedDomains { get; set; } = ["local.test", "localhost"];
    public bool AllowOutboundFromAuthenticatedUsers { get; set; } = true;
    public int MaxRecipientsPerMessage { get; set; } = 50;
    public int OutboundParallelism { get; set; } = 2;
    public int OutboundMessagesPerMinute { get; set; } = 30;
    public int MaxDeliveryAttempts { get; set; } = 5;
    public bool OutboundEnabled { get; set; } = true;
    public bool DirectMxDeliveryEnabled { get; set; } = false;
    public string? RelayHost { get; set; }
    public int RelayPort { get; set; } = 25;
    public string? RelayUser { get; set; }
    public string? RelayPassword { get; set; }
    public bool UseStartTls { get; set; } = false;
    public string DkimDomain { get; set; } = "local.test";
    public string DkimSelector { get; set; } = "gh";
    public string DkimPrivateKeyPath { get; set; } = "dkim-private.pem";
    public bool SpfCheckEnabled { get; set; } = true;
    public string DmarcPolicy { get; set; } = "quarantine";
    public string DmarcReportMailTo { get; set; } = "postmaster@local.test";
    public string BouncePostmaster { get; set; } = "postmaster@local.test";
}


internal sealed class ImapServer(IPAddress address, AppConfig config, UserStore users, MailStore mailStore)
{
    private readonly MailServerOptions _options = config.MailServer;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var listener = new TcpListener(address, _options.ImapPort);
        listener.Start();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(cancellationToken);
                _ = Task.Run(() => HandleClientAsync(client, cancellationToken), cancellationToken);
            }
        }
        catch (OperationCanceledException) { }
        finally { listener.Stop(); }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using var _ = client;
        await using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        await using var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
        var session = new ImapSession();
        await writer.WriteLineAsync($"* OK {_options.HostName} GH.MailServer IMAP4rev1 ready");

        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null)
                break;
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var parts = SplitCommand(line);
            if (parts.Length < 2)
            {
                await writer.WriteLineAsync("* BAD Invalid command");
                continue;
            }

            var tag = parts[0];
            var command = parts[1].ToUpperInvariant();
            var args = parts.Length > 2 ? line[(line.IndexOf(parts[1], StringComparison.Ordinal) + parts[1].Length)..].Trim() : string.Empty;

            if (command == "CAPABILITY")
            {
                await writer.WriteLineAsync("* CAPABILITY IMAP4rev1 AUTH=PLAIN UIDPLUS");
                await writer.WriteLineAsync($"{tag} OK CAPABILITY completed");
            }
            else if (command == "NOOP")
            {
                await writer.WriteLineAsync($"{tag} OK NOOP completed");
            }
            else if (command == "LOGOUT")
            {
                await writer.WriteLineAsync("* BYE GH.MailServer logging out");
                await writer.WriteLineAsync($"{tag} OK LOGOUT completed");
                break;
            }
            else if (command == "LOGIN")
            {
                var loginParts = SplitCommand(args);
                if (loginParts.Length < 2)
                {
                    await writer.WriteLineAsync($"{tag} BAD LOGIN expects user and password");
                    continue;
                }
                var user = users.Validate(Unquote(loginParts[0]), Unquote(loginParts[1]));
                if (user is null)
                    await writer.WriteLineAsync($"{tag} NO LOGIN failed");
                else
                {
                    session.User = user;
                    await writer.WriteLineAsync($"{tag} OK LOGIN completed");
                }
            }
            else if (session.User is null)
            {
                await writer.WriteLineAsync($"{tag} NO Authenticate first");
            }
            else if (command == "LIST")
            {
                await writer.WriteLineAsync("* LIST (\\HasNoChildren) \"/\" INBOX");
                await writer.WriteLineAsync($"{tag} OK LIST completed");
            }
            else if (command == "SELECT" || command == "EXAMINE")
            {
                var mailbox = NormalizeMailbox(args);
                if (!string.Equals(mailbox, "Inbox", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync($"{tag} NO Mailbox not found");
                    continue;
                }

                session.SelectedMailbox = "Inbox";
                session.Messages = mailStore.ListMessages(session.User.Email, "Inbox").ToList();
                var uidValidity = Math.Abs(session.User.Email.ToUpperInvariant().GetHashCode());
                var uidNext = session.Messages.Count == 0 ? 1 : session.Messages.Max(x => x.Uid) + 1;
                await writer.WriteLineAsync($"* {session.Messages.Count} EXISTS");
                await writer.WriteLineAsync("* 0 RECENT");
                await writer.WriteLineAsync("* FLAGS (\\Seen \\Answered \\Flagged \\Deleted \\Draft)");
                await writer.WriteLineAsync("* OK [PERMANENTFLAGS (\\Seen \\Deleted)] Limited flags supported");
                await writer.WriteLineAsync($"* OK [UIDVALIDITY {uidValidity}] UIDs valid");
                await writer.WriteLineAsync($"* OK [UIDNEXT {uidNext}] Predicted next UID");
                await writer.WriteLineAsync($"{tag} OK [{(command == "EXAMINE" ? "READ-ONLY" : "READ-WRITE")}] {command} completed");
            }
            else if (command == "FETCH")
            {
                await FetchAsync(writer, tag, session, args, byUid: false);
            }
            else if (command == "UID")
            {
                var uidParts = SplitCommand(args);
                if (uidParts.Length >= 2 && uidParts[0].Equals("FETCH", StringComparison.OrdinalIgnoreCase))
                {
                    var fetchArgs = args[(args.IndexOf(uidParts[0], StringComparison.Ordinal) + uidParts[0].Length)..].Trim();
                    await FetchAsync(writer, tag, session, fetchArgs, byUid: true);
                }
                else
                {
                    await writer.WriteLineAsync($"{tag} BAD UID command not implemented");
                }
            }
            else if (command == "STORE")
            {
                await writer.WriteLineAsync($"{tag} OK STORE completed");
            }
            else if (command == "EXPUNGE")
            {
                await writer.WriteLineAsync($"{tag} OK EXPUNGE completed");
            }
            else
            {
                await writer.WriteLineAsync($"{tag} BAD Command not implemented");
            }
        }
    }

    private async Task FetchAsync(StreamWriter writer, string tag, ImapSession session, string args, bool byUid)
    {
        if (session.User is null || session.SelectedMailbox is null)
        {
            await writer.WriteLineAsync($"{tag} NO Select mailbox first");
            return;
        }

        var parts = SplitCommand(args);
        if (parts.Length == 0)
        {
            await writer.WriteLineAsync($"{tag} BAD FETCH expects sequence set");
            return;
        }

        var selected = SelectMessages(session.Messages, parts[0], byUid).ToList();
        var wantsBody = args.Contains("BODY[]", StringComparison.OrdinalIgnoreCase) || args.Contains("RFC822", StringComparison.OrdinalIgnoreCase);
        var wantsHeader = args.Contains("BODY.PEEK[HEADER]", StringComparison.OrdinalIgnoreCase) || args.Contains("BODY[HEADER]", StringComparison.OrdinalIgnoreCase);

        foreach (var message in selected)
        {
            var text = mailStore.ReadMessageText(message);
            if (wantsHeader)
                text = text.Split("\r\n\r\n", 2, StringSplitOptions.None)[0] + "\r\n\r\n";

            if (wantsBody || wantsHeader)
            {
                var bytes = Encoding.UTF8.GetByteCount(text);
                var bodyName = wantsHeader ? "BODY[HEADER]" : "BODY[]";
                await writer.WriteLineAsync($"* {message.Sequence} FETCH (UID {message.Uid} RFC822.SIZE {message.Size} {bodyName} {{{bytes}}}");
                await writer.WriteAsync(text);
                await writer.WriteLineAsync(")");
            }
            else
            {
                await writer.WriteLineAsync($"* {message.Sequence} FETCH (UID {message.Uid} RFC822.SIZE {message.Size} FLAGS ())");
            }
        }

        await writer.WriteLineAsync($"{tag} OK FETCH completed");
    }

    private static IEnumerable<MailMessageInfo> SelectMessages(IReadOnlyList<MailMessageInfo> messages, string set, bool byUid)
    {
        if (set == "*")
        {
            if (messages.Count > 0)
                yield return messages[^1];
            yield break;
        }

        foreach (var part in set.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Contains(':'))
            {
                var bounds = part.Split(':', 2);
                var start = ParseBound(bounds[0], messages, byUid, first: true);
                var end = ParseBound(bounds[1], messages, byUid, first: false);
                if (start > end) (start, end) = (end, start);
                foreach (var m in messages.Where(x => InRange(byUid ? x.Uid : x.Sequence, start, end)))
                    yield return m;
            }
            else if (long.TryParse(part, out var value))
            {
                var found = messages.FirstOrDefault(x => (byUid ? x.Uid : x.Sequence) == value);
                if (found is not null)
                    yield return found;
            }
        }
    }

    private static long ParseBound(string value, IReadOnlyList<MailMessageInfo> messages, bool byUid, bool first)
    {
        if (value == "*")
        {
            if (messages.Count == 0)
                return first ? 1 : 0;
            return byUid ? messages.Max(x => x.Uid) : messages.Max(x => x.Sequence);
        }
        return long.TryParse(value, out var n) ? n : 1;
    }

    private static bool InRange(long value, long start, long end) => value >= start && value <= end;

    private static string NormalizeMailbox(string value)
    {
        value = Unquote(value.Trim());
        return string.Equals(value, "INBOX", StringComparison.OrdinalIgnoreCase) ? "Inbox" : value;
    }

    private static string[] SplitCommand(string value)
    {
        var result = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (ch == '"')
            {
                quoted = !quoted;
                sb.Append(ch);
                continue;
            }
            if (!quoted && char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0)
                {
                    result.Add(sb.ToString());
                    sb.Clear();
                }
                continue;
            }
            sb.Append(ch);
        }
        if (sb.Length > 0)
            result.Add(sb.ToString());
        return result.ToArray();
    }

    private static string Unquote(string value)
    {
        value = value.Trim();
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            return value[1..^1].Replace("\\\"", "\"");
        return value;
    }
}

internal sealed class ImapSession
{
    public LocalUser? User { get; set; }
    public string? SelectedMailbox { get; set; }
    public List<MailMessageInfo> Messages { get; set; } = [];
}

internal sealed class SmtpServer(IPAddress address, AppConfig config, UserStore users, MailStore mailStore, QueueStore queueStore)
{
    private readonly MailServerOptions _options = config.MailServer;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var listener = new TcpListener(address, _options.Port);
        listener.Start();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(cancellationToken);
                _ = Task.Run(() => HandleClientAsync(client, cancellationToken), cancellationToken);
            }
        }
        catch (OperationCanceledException) { }
        finally { listener.Stop(); }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using var _ = client;
        await using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        await using var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
        var session = new SmtpSession();
        var remoteIp = ((IPEndPoint?)client.Client.RemoteEndPoint)?.Address?.ToString() ?? "127.0.0.1";
        await ReplyAsync(writer, 220, $"{_options.HostName} GH.MailServer SMTP ready");

        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null) break;
            var upper = line.ToUpperInvariant();

            if (upper.StartsWith("HELO ") || upper.StartsWith("EHLO "))
            {
                session.Helo = line[5..].Trim();
                if (upper.StartsWith("EHLO "))
                {
                    await writer.WriteLineAsync($"250-{_options.HostName} Hello {session.Helo}");
                    await writer.WriteLineAsync("250-AUTH LOGIN PLAIN");
                    await writer.WriteLineAsync($"250-SIZE {_options.MaxMessageSizeBytes}");
                    await writer.WriteLineAsync("250-8BITMIME");
                    await writer.WriteLineAsync("250 HELP");
                }
                else await ReplyAsync(writer, 250, $"{_options.HostName} Hello {session.Helo}");
            }
            else if (upper.StartsWith("AUTH LOGIN"))
            {
                await AuthLoginAsync(reader, writer, session, line, cancellationToken);
            }
            else if (upper.StartsWith("AUTH PLAIN"))
            {
                await AuthPlainAsync(writer, session, line);
            }
            else if (upper.StartsWith("MAIL FROM:"))
            {
                var sender = ExtractAddress(line[10..]);
                if (!CanUseSender(session, sender))
                {
                    await ReplyAsync(writer, 553, "Sender denied");
                    continue;
                }
                session.From = sender;
                session.To.Clear();
                session.Data.Clear();
                await ReplyAsync(writer, 250, "Sender OK");
            }
            else if (upper.StartsWith("RCPT TO:"))
            {
                if (string.IsNullOrWhiteSpace(session.From)) { await ReplyAsync(writer, 503, "Need MAIL FROM first"); continue; }
                if (session.To.Count >= _options.MaxRecipientsPerMessage) { await ReplyAsync(writer, 452, "Too many recipients"); continue; }
                var recipient = ExtractAddress(line[8..]);
                var local = users.FindByEmail(recipient);
                var localDomain = IsLocalDomain(recipient);
                var externalAllowed = session.AuthenticatedUser is not null && _options.AllowOutboundFromAuthenticatedUsers;
                if (localDomain && local is null) { await ReplyAsync(writer, 550, "Mailbox does not exist"); continue; }
                if (!localDomain && !externalAllowed) { await ReplyAsync(writer, 550, "Relay denied: authenticate first"); continue; }
                session.To.Add(recipient);
                await ReplyAsync(writer, 250, "Recipient OK");
            }
            else if (upper == "DATA")
            {
                if (string.IsNullOrWhiteSpace(session.From) || session.To.Count == 0) { await ReplyAsync(writer, 503, "Need MAIL FROM and RCPT TO first"); continue; }
                await ReplyAsync(writer, 354, "End data with <CR><LF>.<CR><LF>");
                session.Data.Clear();
                var size = 0L;
                var tooLarge = false;
                while (true)
                {
                    var dataLine = await reader.ReadLineAsync(cancellationToken);
                    if (dataLine is null || dataLine == ".") break;
                    if (dataLine.StartsWith("..")) dataLine = dataLine[1..];
                    size += Encoding.UTF8.GetByteCount(dataLine) + 2;
                    if (size > _options.MaxMessageSizeBytes) { tooLarge = true; continue; }
                    if (!tooLarge) session.Data.Add(dataLine);
                }
                if (tooLarge) { session.Data.Clear(); await ReplyAsync(writer, 552, "Message size exceeds fixed limit"); continue; }

                if (_options.SpfCheckEnabled && session.AuthenticatedUser is null && !IsLocalDomain(session.From))
                {
                    var spf = await SpfChecker.CheckAsync(remoteIp, session.From, session.Helo, cancellationToken);
                    if (spf.Result == SpfResult.Fail)
                    {
                        await ReplyAsync(writer, 550, "SPF check failed");
                        session.ResetEnvelope();
                        continue;
                    }
                    if (spf.Result == SpfResult.SoftFail || spf.Result == SpfResult.Neutral)
                        session.Data.Insert(0, $"X-GH-MailServer-SPF: {spf.ResultText}; client-ip={remoteIp}; envelope-from={session.From}");
                }

                var message = ReceivedMessage.FromSession(session, _options.HostName);
                var localRecipients = session.To.Where(IsLocalDomain).ToArray();
                var externalRecipients = session.To.Where(x => !IsLocalDomain(x)).ToArray();
                if (localRecipients.Length > 0)
                    foreach (var p in await mailStore.SaveLocalAsync(message, localRecipients, cancellationToken)) Console.WriteLine($"Inbox: {p}");
                if (externalRecipients.Length > 0)
                    foreach (var p in await queueStore.EnqueueAsync(message, externalRecipients, cancellationToken)) Console.WriteLine($"Queued: {p}");
                session.ResetEnvelope();
                await ReplyAsync(writer, 250, "Message accepted");
            }
            else if (upper == "RSET") { session.ResetEnvelope(); await ReplyAsync(writer, 250, "Reset OK"); }
            else if (upper == "NOOP") await ReplyAsync(writer, 250, "OK");
            else if (upper == "QUIT") { await ReplyAsync(writer, 221, "Bye"); break; }
            else await ReplyAsync(writer, 502, "Command not implemented");
        }
    }

    private async Task AuthLoginAsync(StreamReader reader, StreamWriter writer, SmtpSession session, string command, CancellationToken ct)
    {
        string? login64 = command.Length > "AUTH LOGIN".Length ? command["AUTH LOGIN".Length..].Trim() : null;
        if (string.IsNullOrWhiteSpace(login64)) { await writer.WriteLineAsync("334 VXNlcm5hbWU6"); login64 = await reader.ReadLineAsync(ct); }
        await writer.WriteLineAsync("334 UGFzc3dvcmQ6");
        var password64 = await reader.ReadLineAsync(ct);
        var login = DecodeBase64(login64);
        var password = DecodeBase64(password64);
        var user = users.Validate(login, password);
        if (user is null) await ReplyAsync(writer, 535, "Authentication failed");
        else { session.AuthenticatedUser = user; await ReplyAsync(writer, 235, "Authentication successful"); }
    }

    private async Task AuthPlainAsync(StreamWriter writer, SmtpSession session, string command)
    {
        var token = command["AUTH PLAIN".Length..].Trim();
        var plain = DecodeBase64(token);
        var parts = plain.Split('\0');
        var login = parts.Length >= 2 ? parts[^2] : string.Empty;
        var pass = parts.Length >= 1 ? parts[^1] : string.Empty;
        var user = users.Validate(login, pass);
        if (user is null) await ReplyAsync(writer, 535, "Authentication failed");
        else { session.AuthenticatedUser = user; await ReplyAsync(writer, 235, "Authentication successful"); }
    }

    private bool CanUseSender(SmtpSession session, string sender)
    {
        if (!IsLocalDomain(sender)) return session.AuthenticatedUser is not null;
        var local = users.FindByEmail(sender);
        if (local is null) return false;
        if (session.AuthenticatedUser is null) return true;
        return string.Equals(local.Email, session.AuthenticatedUser.Email, StringComparison.OrdinalIgnoreCase) || session.AuthenticatedUser.Role.Equals("admin", StringComparison.OrdinalIgnoreCase);
    }

    private bool IsLocalDomain(string address)
    {
        var at = address.LastIndexOf('@');
        if (at < 0 || at == address.Length - 1) return false;
        var domain = address[(at + 1)..].Trim();
        return _options.AllowedDomains.Any(x => string.Equals(x, domain, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task ReplyAsync(StreamWriter writer, int code, string text) => await writer.WriteLineAsync($"{code} {text}");
    private static string ExtractAddress(string value) { value = value.Trim(); if (value.StartsWith('<') && value.Contains('>')) value = value[1..value.IndexOf('>')]; return value.Trim(); }
    private static string DecodeBase64(string? value) { try { return Encoding.UTF8.GetString(Convert.FromBase64String(value ?? "")); } catch { return string.Empty; } }
}

internal sealed class SmtpSession
{
    public string? Helo { get; set; }
    public string? From { get; set; }
    public LocalUser? AuthenticatedUser { get; set; }
    public List<string> To { get; } = [];
    public List<string> Data { get; } = [];
    public void ResetEnvelope() { From = null; To.Clear(); Data.Clear(); }
}

internal sealed class ReceivedMessage
{
    public string Id { get; set; } = $"{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}";
    public string From { get; set; } = "";
    public List<string> To { get; set; } = [];
    public string RawBody { get; set; } = "";
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public string HostName { get; set; } = "";

    public static ReceivedMessage FromSession(SmtpSession session, string hostName) => new()
    {
        From = session.From ?? "",
        To = session.To.ToList(),
        RawBody = string.Join("\r\n", session.Data) + "\r\n",
        HostName = hostName
    };

    public string ToEml()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Received: by {HostName} with GH.MailServer; {CreatedUtc:R}");
        sb.AppendLine($"X-GH-MailServer-MessageId: {Id}");
        sb.AppendLine($"X-GH-MailServer-Envelope-From: {From}");
        sb.AppendLine($"X-GH-MailServer-Envelope-To: {string.Join(", ", To)}");
        sb.AppendLine();
        sb.Append(RawBody);
        return sb.ToString();
    }
}

internal sealed class LocalUser
{
    public string Login { get; set; } = "";
    public string Domain { get; set; } = "";
    public string Password { get; set; } = "";
    public string Role { get; set; } = "user";
    public bool Enabled { get; set; } = true;
    public string Email => $"{Login}@{Domain}";
}

internal sealed class UsersFile { public List<LocalUser> Users { get; set; } = []; }

internal sealed class UserStore
{
    private readonly List<LocalUser> _users;
    public IReadOnlyList<LocalUser> Users => _users;
    public UserStore(string path, List<string> allowedDomains)
    {
        if (!File.Exists(path)) SeedFiles.WriteUsers(path, allowedDomains);
        var data = JsonSerializer.Deserialize<UsersFile>(File.ReadAllText(path), JsonOptions.Default) ?? new UsersFile();
        _users = data.Users.Where(x => x.Enabled).ToList();
    }
    public LocalUser? FindByEmail(string email) => _users.FirstOrDefault(u => string.Equals(u.Email, email, StringComparison.OrdinalIgnoreCase));
    public LocalUser? Validate(string loginOrEmail, string password)
    {
        var user = loginOrEmail.Contains('@') ? FindByEmail(loginOrEmail) : _users.FirstOrDefault(x => x.Login.Equals(loginOrEmail, StringComparison.OrdinalIgnoreCase));
        return user is not null && user.Password == password ? user : null;
    }
}

internal sealed class MailStore(string root)
{
    public async Task<IReadOnlyList<string>> SaveLocalAsync(ReceivedMessage message, IEnumerable<string> recipients, CancellationToken ct)
    {
        var result = new List<string>();
        foreach (var recipient in recipients.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var folder = GetMailboxFolder(recipient, "Inbox");
            Directory.CreateDirectory(folder);
            var emlPath = Path.Combine(folder, message.Id + ".eml");
            await File.WriteAllTextAsync(emlPath, message.ToEml(), Encoding.UTF8, ct);
            await AppendIndexAsync(folder, message, recipient, "Inbox", ct);
            result.Add(emlPath);
        }
        return result;
    }

    public string GetMailboxFolder(string email, string mailbox)
    {
        var cleanMailbox = string.Equals(mailbox, "INBOX", StringComparison.OrdinalIgnoreCase) ? "Inbox" : SafeName(mailbox);
        return Path.Combine(root, SafeName(email), cleanMailbox);
    }

    public IReadOnlyList<MailMessageInfo> ListMessages(string email, string mailbox = "Inbox")
    {
        var folder = GetMailboxFolder(email, mailbox);
        if (!Directory.Exists(folder))
            return Array.Empty<MailMessageInfo>();

        var files = Directory.EnumerateFiles(folder, "*.eml")
            .OrderBy(File.GetCreationTimeUtc)
            .Select((path, index) => new MailMessageInfo(index + 1, BuildUid(path), path, new FileInfo(path).Length))
            .ToList();

        return files;
    }

    public string ReadMessageText(MailMessageInfo message)
    {
        return File.ReadAllText(message.Path, Encoding.UTF8).Replace("\r\n", "\n").Replace("\n", "\r\n");
    }

    private static long BuildUid(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        using var sha = SHA256.Create();
        var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(name));
        var uid = BitConverter.ToUInt32(bytes, 0);
        return uid == 0 ? 1 : uid;
    }

    private static async Task AppendIndexAsync(string folder, ReceivedMessage message, string recipient, string mailbox, CancellationToken ct)
    {
        var path = Path.Combine(folder, "index.jsonl");
        var row = JsonSerializer.Serialize(new { message.Id, message.From, To = recipient, Mailbox = mailbox, message.CreatedUtc, File = message.Id + ".eml" }, JsonOptions.Default);
        await File.AppendAllTextAsync(path, row + Environment.NewLine, Encoding.UTF8, ct);
    }

    public static string SafeName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray();
        return new string(chars).Replace('@', '_');
    }
}

internal sealed record MailMessageInfo(int Sequence, long Uid, string Path, long Size);

internal sealed class QueueStore(string root)
{
    private string Pending => Path.Combine(root, "pending");
    private string Processing => Path.Combine(root, "processing");
    private string Sent => Path.Combine(root, "sent");
    private string Failed => Path.Combine(root, "failed");
    private string Bounced => Path.Combine(root, "bounced");

    public async Task<IReadOnlyList<string>> EnqueueAsync(ReceivedMessage message, IEnumerable<string> recipients, CancellationToken ct)
    {
        Directory.CreateDirectory(Pending);
        var result = new List<string>();
        foreach (var recipient in recipients.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var item = QueueItem.FromMessage(message, recipient);
            var path = Path.Combine(Pending, item.Id + ".json");
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(item, JsonOptions.Default), Encoding.UTF8, ct);
            result.Add(path);
        }
        return result;
    }

    public QueueCounters GetCounters() => new(Count(Pending), Count(Sent), Count(Failed), Count(Bounced));
    private static int Count(string dir) => Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*.json").Count() : 0;

    public IEnumerable<string> TryTakePending(int max)
    {
        Directory.CreateDirectory(Pending);
        Directory.CreateDirectory(Processing);

        foreach (var path in Directory.EnumerateFiles(Pending, "*.json").OrderBy(File.GetCreationTimeUtc).Take(max))
        {
            var dest = Path.Combine(Processing, Path.GetFileName(path));
            var moved = false;

            try
            {
                File.Move(path, dest);
                moved = true;
            }
            catch
            {
                // Another worker may have taken it, or the file may be locked. Skip safely.
            }

            if (moved)
                yield return dest;
        }
    }
    public QueueItem Read(string path) => JsonSerializer.Deserialize<QueueItem>(File.ReadAllText(path), JsonOptions.Default)!;
    public void MarkSent(string processingPath, QueueItem item) => MoveWithUpdate(processingPath, Sent, item);
    public void MarkFailed(string processingPath, QueueItem item) => MoveWithUpdate(processingPath, Failed, item);
    public void MarkBounced(string processingPath, QueueItem item) => MoveWithUpdate(processingPath, Bounced, item);
    public void RetryLater(string processingPath, QueueItem item)
    {
        item.NextAttemptUtc = DateTimeOffset.UtcNow.AddMinutes(Math.Min(60, Math.Pow(2, Math.Max(1, item.Attempts))));
        MoveWithUpdate(processingPath, Pending, item);
    }
    private static void MoveWithUpdate(string source, string folder, QueueItem item)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(source, JsonSerializer.Serialize(item, JsonOptions.Default), Encoding.UTF8);
        var dest = Path.Combine(folder, Path.GetFileName(source));
        if (File.Exists(dest)) File.Delete(dest);
        File.Move(source, dest);
    }
}

internal sealed record QueueCounters(int Pending, int Sent, int Failed, int Bounced);

internal sealed class QueueItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string MessageId { get; set; } = "";
    public string From { get; set; } = "";
    public string Recipient { get; set; } = "";
    public string Eml { get; set; } = "";
    public int Attempts { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset NextAttemptUtc { get; set; } = DateTimeOffset.UtcNow;
    public string LastError { get; set; } = "";
    public static QueueItem FromMessage(ReceivedMessage m, string recipient) => new() { MessageId = m.Id, From = m.From, Recipient = recipient, Eml = m.ToEml() };
}

internal sealed class OutboundWorker(AppConfig config, QueueStore queue)
{
    private readonly MailServerOptions _options = config.MailServer;
    private readonly SemaphoreSlim _parallel = new(Math.Max(1, config.MailServer.OutboundParallelism));
    private DateTimeOffset _windowStart = DateTimeOffset.UtcNow;
    private int _sentInWindow;

    public async Task RunAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(_options.QueuePath);
        while (!ct.IsCancellationRequested)
        {
            if (!_options.OutboundEnabled) { await Task.Delay(3000, ct); continue; }
            var files = queue.TryTakePending(_options.OutboundParallelism).ToArray();
            if (files.Length == 0) { await Task.Delay(1000, ct); continue; }
            foreach (var file in files)
            {
                await _parallel.WaitAsync(ct);
                _ = Task.Run(async () => { try { await ProcessAsync(file, ct); } finally { _parallel.Release(); } }, ct);
            }
        }
    }

    private async Task ProcessAsync(string path, CancellationToken ct)
    {
        var item = queue.Read(path);
        if (item.NextAttemptUtc > DateTimeOffset.UtcNow) { queue.RetryLater(path, item); return; }
        await RateLimitAsync(ct);
        item.Attempts++;
        try
        {
            if (string.IsNullOrWhiteSpace(_options.RelayHost) && !_options.DirectMxDeliveryEnabled)
                throw new InvalidOperationException("Outbound delivery disabled: set RelayHost or DirectMxDeliveryEnabled=true.");
            item.Eml = DkimSigner.SignIfPossible(_options, item.Eml, item.From);
            await SmtpDelivery.SendAsync(_options, item, ct);
            queue.MarkSent(path, item);
            Console.WriteLine($"Sent: {item.Recipient}");
        }
        catch (Exception ex)
        {
            item.LastError = ex.Message;
            if (item.Attempts >= _options.MaxDeliveryAttempts) queue.MarkFailed(path, item); else queue.RetryLater(path, item);
            Console.WriteLine($"Delivery failed: {item.Recipient} / {ex.Message}");
        }
    }

    private async Task RateLimitAsync(CancellationToken ct)
    {
        if ((DateTimeOffset.UtcNow - _windowStart).TotalMinutes >= 1) { _windowStart = DateTimeOffset.UtcNow; _sentInWindow = 0; }
        if (_sentInWindow >= Math.Max(1, _options.OutboundMessagesPerMinute))
        {
            var delay = _windowStart.AddMinutes(1) - DateTimeOffset.UtcNow;
            if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
            _windowStart = DateTimeOffset.UtcNow; _sentInWindow = 0;
        }
        _sentInWindow++;
    }
}

internal static class SmtpDelivery
{
    public static async Task SendAsync(MailServerOptions options, QueueItem item, CancellationToken ct)
    {
        var targets = await ResolveTargetsAsync(options, item.Recipient, ct);
        Exception? lastError = null;

        foreach (var target in targets)
        {
            try
            {
                await SendToTargetAsync(options, item, target.Host, target.Port, ct);
                return;
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        throw new IOException($"All delivery targets failed for {item.Recipient}: {lastError?.Message}", lastError);
    }

    private static async Task<IReadOnlyList<SmtpTarget>> ResolveTargetsAsync(MailServerOptions options, string recipient, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(options.RelayHost))
            return [new SmtpTarget(options.RelayHost, options.RelayPort <= 0 ? 587 : options.RelayPort, 0)];

        if (!options.DirectMxDeliveryEnabled)
            throw new InvalidOperationException("Outbound delivery disabled: set RelayHost or DirectMxDeliveryEnabled=true.");

        var domain = recipient.Split('@').LastOrDefault()?.Trim();
        if (string.IsNullOrWhiteSpace(domain))
            throw new InvalidOperationException($"Invalid recipient address: {recipient}");

        var mx = await MxResolver.ResolveAsync(domain, ct);
        if (mx.Count > 0)
            return mx.Select(x => new SmtpTarget(x.Host, 25, x.Preference)).ToList();

        // RFC fallback: when no MX exists, try the domain itself as an SMTP host.
        return [new SmtpTarget(domain, 25, 0)];
    }

    private static async Task SendToTargetAsync(MailServerOptions options, QueueItem item, string host, int port, CancellationToken ct)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(host, port, ct);

        await using var networkStream = client.GetStream();
        Stream activeStream = networkStream;
        using var reader = new StreamReader(activeStream, Encoding.ASCII, leaveOpen: true);
        await using var writer = new StreamWriter(activeStream, Encoding.ASCII, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };

        await ExpectAsync(reader, 220, ct);
        var capabilities = await EhloAsync(writer, reader, options.HostName, ct);

        if (options.UseStartTls && capabilities.Contains("STARTTLS", StringComparer.OrdinalIgnoreCase))
        {
            await writer.WriteLineAsync("STARTTLS");
            await ExpectAsync(reader, 220, ct);

            // Re-wrap streams after TLS upgrade.
            var ssl = new SslStream(networkStream, leaveInnerStreamOpen: false, (sender, certificate, chain, errors) => true);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck
            }, ct);

            activeStream = ssl;
            using var tlsReader = new StreamReader(activeStream, Encoding.ASCII, leaveOpen: true);
            await using var tlsWriter = new StreamWriter(activeStream, Encoding.ASCII, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
            await EhloAsync(tlsWriter, tlsReader, options.HostName, ct);
            await AuthenticateIfNeededAsync(tlsWriter, tlsReader, options, ct);
            await SendEnvelopeAndDataAsync(tlsWriter, tlsReader, item, ct);
            await tlsWriter.WriteLineAsync("QUIT");
            return;
        }

        await AuthenticateIfNeededAsync(writer, reader, options, ct);
        await SendEnvelopeAndDataAsync(writer, reader, item, ct);
        await writer.WriteLineAsync("QUIT");
    }

    private static async Task<IReadOnlyList<string>> EhloAsync(StreamWriter writer, StreamReader reader, string hostName, CancellationToken ct)
    {
        await writer.WriteLineAsync($"EHLO {hostName}");
        var lines = await ReadResponseAsync(reader, ct);

        if (lines.Count == 0 || !lines[0].StartsWith("250", StringComparison.Ordinal))
        {
            await writer.WriteLineAsync($"HELO {hostName}");
            await ExpectAsync(reader, 250, ct);
            return [];
        }

        return lines
            .Select(x => x.Length > 4 ? x[4..].Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "" : "")
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .ToArray();
    }

    private static async Task AuthenticateIfNeededAsync(StreamWriter writer, StreamReader reader, MailServerOptions options, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(options.RelayUser))
            return;

        await writer.WriteLineAsync("AUTH LOGIN");
        await ExpectAsync(reader, 334, ct);
        await writer.WriteLineAsync(Convert.ToBase64String(Encoding.UTF8.GetBytes(options.RelayUser)));
        await ExpectAsync(reader, 334, ct);
        await writer.WriteLineAsync(Convert.ToBase64String(Encoding.UTF8.GetBytes(options.RelayPassword ?? "")));
        await ExpectAsync(reader, 235, ct);
    }

    private static async Task SendEnvelopeAndDataAsync(StreamWriter writer, StreamReader reader, QueueItem item, CancellationToken ct)
    {
        await writer.WriteLineAsync($"MAIL FROM:<{item.From}>");
        await ExpectAnyAsync(reader, [250, 251], ct);
        await writer.WriteLineAsync($"RCPT TO:<{item.Recipient}>");
        await ExpectAnyAsync(reader, [250, 251], ct);
        await writer.WriteLineAsync("DATA");
        await ExpectAsync(reader, 354, ct);

        foreach (var line in item.Eml.Replace("\r\n", "\n").Split('\n'))
            await writer.WriteLineAsync(line.StartsWith('.') ? "." + line.TrimEnd('\r') : line.TrimEnd('\r'));

        await writer.WriteLineAsync(".");
        await ExpectAsync(reader, 250, ct);
    }

    private static async Task ExpectAsync(StreamReader reader, int code, CancellationToken ct)
    {
        var lines = await ReadResponseAsync(reader, ct);
        if (lines.Count == 0 || !lines[0].StartsWith(code.ToString(), StringComparison.Ordinal))
            throw new IOException(lines.Count == 0 ? "Empty SMTP response" : lines[^1]);
    }

    private static async Task ExpectAnyAsync(StreamReader reader, int[] codes, CancellationToken ct)
    {
        var lines = await ReadResponseAsync(reader, ct);
        if (lines.Count == 0 || !codes.Any(c => lines[0].StartsWith(c.ToString(), StringComparison.Ordinal)))
            throw new IOException(lines.Count == 0 ? "Empty SMTP response" : lines[^1]);
    }

    private static async Task<List<string>> ReadResponseAsync(StreamReader reader, CancellationToken ct)
    {
        var result = new List<string>();
        while (true)
        {
            var line = await reader.ReadLineAsync(ct) ?? throw new IOException("Connection closed");
            result.Add(line);
            if (line.Length < 4 || line[3] != '-')
                return result;
        }
    }
}


internal static class DkimKeyStore
{
    public static void CreatePrivateKey(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        using var rsa = RSA.Create(2048);
        File.WriteAllText(path, rsa.ExportRSAPrivateKeyPem(), Encoding.ASCII);
    }

    public static RSA LoadPrivateKey(string path)
    {
        var pem = File.ReadAllText(path, Encoding.ASCII);
        var rsa = RSA.Create();
        rsa.ImportFromPem(pem);
        return rsa;
    }
}

internal static class DkimDnsRecordGenerator
{
    public static string BuildTxtRecord(string privateKeyPath, string domain, string selector)
    {
        if (!File.Exists(privateKeyPath))
            return $"DKIM key not found. Run: dkim init {domain}";

        using var rsa = DkimKeyStore.LoadPrivateKey(privateKeyPath);
        var publicKey = Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo());
        return $"{selector}._domainkey.{domain} TXT \"v=DKIM1; k=rsa; p={publicKey}\"";
    }
}

internal static class DkimSigner
{
    private static readonly string[] PreferredHeaders =
    [
        "from", "to", "subject", "date", "message-id", "mime-version", "content-type", "list-unsubscribe"
    ];

    public static string SignIfPossible(MailServerOptions options, string eml, string envelopeFrom)
    {
        if (string.IsNullOrWhiteSpace(options.DkimPrivateKeyPath) || !File.Exists(options.DkimPrivateKeyPath))
            return eml;
        if (eml.StartsWith("DKIM-Signature:", StringComparison.OrdinalIgnoreCase) || eml.Contains("\r\nDKIM-Signature:", StringComparison.OrdinalIgnoreCase))
            return eml;

        try
        {
            var domain = !string.IsNullOrWhiteSpace(options.DkimDomain)
                ? options.DkimDomain
                : (envelopeFrom.Split('@').LastOrDefault() ?? options.AllowedDomains.FirstOrDefault() ?? "local.test");
            var selector = string.IsNullOrWhiteSpace(options.DkimSelector) ? "gh" : options.DkimSelector;
            return Sign(eml, domain, selector, options.DkimPrivateKeyPath);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"DKIM sign skipped: {ex.Message}");
            return eml;
        }
    }

    private static string Sign(string eml, string domain, string selector, string privateKeyPath)
    {
        var normalized = NormalizeNewLines(eml);
        var split = normalized.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var headerText = split >= 0 ? normalized[..split] : normalized;
        var body = split >= 0 ? normalized[(split + 4)..] : "";
        var headers = ParseHeaders(headerText);
        var headersToSign = PreferredHeaders.Where(h => headers.Any(x => x.Name.Equals(h, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (!headersToSign.Contains("from", StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("DKIM requires From header.");

        var bodyHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(SimpleBody(body))));
        var headerNames = string.Join(':', headersToSign);
        var dkimWithoutSignature = $"v=1; a=rsa-sha256; c=relaxed/simple; d={domain}; s={selector}; t={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}; h={headerNames}; bh={bodyHash}; b=";
        var signingData = BuildHeaderSigningData(headers, headersToSign, dkimWithoutSignature);

        using var rsa = DkimKeyStore.LoadPrivateKey(privateKeyPath);
        var signature = Convert.ToBase64String(rsa.SignData(Encoding.UTF8.GetBytes(signingData), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        var dkimHeader = FoldHeader("DKIM-Signature: " + dkimWithoutSignature + signature);
        return dkimHeader + "\r\n" + normalized;
    }

    private static string BuildHeaderSigningData(List<MailHeader> headers, string[] headersToSign, string dkimWithoutSignature)
    {
        var sb = new StringBuilder();
        foreach (var name in headersToSign)
        {
            var header = headers.LastOrDefault(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (header is null)
                continue;
            sb.Append(RelaxedHeader(header.Name, header.Value)).Append("\r\n");
        }
        sb.Append(RelaxedHeader("DKIM-Signature", dkimWithoutSignature));
        return sb.ToString();
    }

    private static List<MailHeader> ParseHeaders(string headerText)
    {
        var result = new List<MailHeader>();
        string? currentName = null;
        var currentValue = new StringBuilder();
        foreach (var line in headerText.Split("\r\n"))
        {
            if (line.StartsWith(' ') || line.StartsWith('\t'))
            {
                if (currentName is not null)
                    currentValue.Append(' ').Append(line.Trim());
                continue;
            }

            Flush();
            var colon = line.IndexOf(':');
            if (colon <= 0)
                continue;
            currentName = line[..colon];
            currentValue.Append(line[(colon + 1)..]);
        }
        Flush();
        return result;

        void Flush()
        {
            if (currentName is null)
                return;
            result.Add(new MailHeader(currentName, currentValue.ToString()));
            currentName = null;
            currentValue.Clear();
        }
    }

    private static string RelaxedHeader(string name, string value)
    {
        var relaxedValue = Regex.Replace(value.Replace("\r", "").Replace("\n", ""), "[ \t]+", " ").Trim();
        return name.ToLowerInvariant().Trim() + ":" + relaxedValue;
    }

    private static string SimpleBody(string body)
    {
        var normalized = NormalizeNewLines(body);
        while (normalized.EndsWith("\r\n\r\n", StringComparison.Ordinal))
            normalized = normalized[..^2];
        if (!normalized.EndsWith("\r\n", StringComparison.Ordinal))
            normalized += "\r\n";
        return normalized;
    }

    private static string NormalizeNewLines(string text) => text.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\r\n");

    private static string FoldHeader(string header)
    {
        const int max = 76;
        if (header.Length <= max)
            return header;
        var sb = new StringBuilder();
        var rest = header;
        var first = true;
        while (rest.Length > max)
        {
            var take = first ? max : max - 1;
            sb.Append(first ? rest[..take] : " " + rest[..take]).Append("\r\n");
            rest = rest[take..];
            first = false;
        }
        sb.Append(first ? rest : " " + rest);
        return sb.ToString();
    }

    private sealed record MailHeader(string Name, string Value);
}

internal sealed record SmtpTarget(string Host, int Port, int Preference);
internal sealed record MxRecord(string Host, int Preference);

internal static class MxResolver
{
    public static async Task<IReadOnlyList<MxRecord>> ResolveAsync(string domain, CancellationToken ct)
    {
        foreach (var dnsServer in GetDnsServers())
        {
            try
            {
                var result = await QueryMxAsync(dnsServer, domain, ct);
                if (result.Count > 0)
                    return result.OrderBy(x => x.Preference).ThenBy(x => x.Host, StringComparer.OrdinalIgnoreCase).ToArray();
            }
            catch
            {
                // Try next resolver.
            }
        }

        return [];
    }

    private static IEnumerable<IPAddress> GetDnsServers()
    {
        if (OperatingSystem.IsWindows())
        {
            yield return IPAddress.Parse("1.1.1.1");
            yield return IPAddress.Parse("8.8.8.8");
            yield break;
        }

        const string resolv = "/etc/resolv.conf";
        if (File.Exists(resolv))
        {
            foreach (var line in File.ReadLines(resolv))
            {
                var trimmed = line.Trim();
                if (!trimmed.StartsWith("nameserver ", StringComparison.OrdinalIgnoreCase))
                    continue;
                var value = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1);
                if (IPAddress.TryParse(value, out var ip))
                    yield return ip;
            }
        }

        yield return IPAddress.Parse("1.1.1.1");
        yield return IPAddress.Parse("8.8.8.8");
    }

    private static async Task<IReadOnlyList<MxRecord>> QueryMxAsync(IPAddress dnsServer, string domain, CancellationToken ct)
    {
        using var udp = new UdpClient();
        udp.Connect(dnsServer, 53);
        var id = RandomNumberGenerator.GetInt32(0, ushort.MaxValue + 1);
        var query = BuildQuery((ushort)id, domain);
        await udp.SendAsync(query, ct);

        var receiveTask = udp.ReceiveAsync(ct).AsTask();
        var completed = await Task.WhenAny(receiveTask, Task.Delay(TimeSpan.FromSeconds(5), ct));
        if (completed != receiveTask)
            throw new TimeoutException("DNS MX query timeout");

        return ParseResponse(receiveTask.Result.Buffer, (ushort)id);
    }

    private static byte[] BuildQuery(ushort id, string domain)
    {
        using var ms = new MemoryStream();
        WriteUInt16(ms, id);
        WriteUInt16(ms, 0x0100); // recursion desired
        WriteUInt16(ms, 1);      // QDCOUNT
        WriteUInt16(ms, 0);      // ANCOUNT
        WriteUInt16(ms, 0);      // NSCOUNT
        WriteUInt16(ms, 0);      // ARCOUNT

        foreach (var label in domain.Trim('.').Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            ms.WriteByte((byte)bytes.Length);
            ms.Write(bytes);
        }

        ms.WriteByte(0);
        WriteUInt16(ms, 15); // MX
        WriteUInt16(ms, 1);  // IN
        return ms.ToArray();
    }

    private static IReadOnlyList<MxRecord> ParseResponse(byte[] data, ushort expectedId)
    {
        if (data.Length < 12)
            return [];
        var id = ReadUInt16(data, 0);
        if (id != expectedId)
            return [];

        var qd = ReadUInt16(data, 4);
        var an = ReadUInt16(data, 6);
        var offset = 12;

        for (var i = 0; i < qd; i++)
        {
            SkipName(data, ref offset);
            offset += 4;
        }

        var result = new List<MxRecord>();
        for (var i = 0; i < an && offset < data.Length; i++)
        {
            SkipName(data, ref offset);
            if (offset + 10 > data.Length)
                break;

            var type = ReadUInt16(data, offset); offset += 2;
            var cls = ReadUInt16(data, offset); offset += 2;
            offset += 4; // TTL
            var rdLength = ReadUInt16(data, offset); offset += 2;
            var rdataStart = offset;

            if (type == 15 && cls == 1 && offset + rdLength <= data.Length)
            {
                var pref = ReadUInt16(data, offset); offset += 2;
                var exchange = ReadName(data, ref offset).TrimEnd('.');
                if (!string.IsNullOrWhiteSpace(exchange))
                    result.Add(new MxRecord(exchange, pref));
            }

            offset = rdataStart + rdLength;
        }

        return result;
    }

    private static string ReadName(byte[] data, ref int offset)
    {
        var labels = new List<string>();
        var jumped = false;
        var originalOffset = offset;
        var jumps = 0;

        while (offset < data.Length)
        {
            var len = data[offset++];
            if (len == 0)
                break;

            if ((len & 0xC0) == 0xC0)
            {
                if (offset >= data.Length)
                    break;
                var pointer = ((len & 0x3F) << 8) | data[offset++];
                if (!jumped)
                    originalOffset = offset;
                offset = pointer;
                jumped = true;
                if (++jumps > 20)
                    break;
                continue;
            }

            if (offset + len > data.Length)
                break;
            labels.Add(Encoding.ASCII.GetString(data, offset, len));
            offset += len;
        }

        if (jumped)
            offset = originalOffset;

        return string.Join('.', labels) + ".";
    }

    private static void SkipName(byte[] data, ref int offset) => _ = ReadName(data, ref offset);
    private static ushort ReadUInt16(byte[] data, int offset) => (ushort)((data[offset] << 8) | data[offset + 1]);
    private static void WriteUInt16(Stream stream, int value)
    {
        stream.WriteByte((byte)((value >> 8) & 0xff));
        stream.WriteByte((byte)(value & 0xff));
    }
}


internal enum SpfResult { None, Pass, Fail, SoftFail, Neutral, TempError, PermError }

internal sealed record SpfCheckResult(SpfResult Result, string ResultText, string Domain, string Record)
{
    public override string ToString() => $"SPF {ResultText}: domain={Domain}; record={Record}";
}

internal static class SpfChecker
{
    public static async Task<SpfCheckResult> CheckAsync(string ipText, string mailFrom, string helo, CancellationToken ct)
    {
        try
        {
            var domain = ExtractDomain(mailFrom);
            if (string.IsNullOrWhiteSpace(domain))
                domain = ExtractDomain(helo);
            if (string.IsNullOrWhiteSpace(domain))
                return new SpfCheckResult(SpfResult.None, "none", "", "");

            var records = await TxtResolver.ResolveAsync(domain, ct);
            var spf = records.FirstOrDefault(x => x.StartsWith("v=spf1", StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrWhiteSpace(spf))
                return new SpfCheckResult(SpfResult.None, "none", domain, "");

            if (!IPAddress.TryParse(ipText, out var ip))
                return new SpfCheckResult(SpfResult.PermError, "permerror", domain, spf);

            var mechanisms = spf.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1);
            foreach (var raw in mechanisms)
            {
                if (raw.StartsWith("redirect=", StringComparison.OrdinalIgnoreCase))
                    return await CheckDomainAsync(ip, raw[9..], ct);
                if (raw.StartsWith("include:", StringComparison.OrdinalIgnoreCase))
                {
                    var include = await CheckDomainAsync(ip, raw[8..], ct);
                    if (include.Result == SpfResult.Pass)
                        return new SpfCheckResult(SpfResult.Pass, "pass", domain, spf);
                    continue;
                }

                var qualifier = raw[0] is '+' or '-' or '~' or '?' ? raw[0] : '+';
                var mech = qualifier == '+' ? raw : raw[1..];
                if (MatchesMechanism(ip, domain, mech))
                    return new SpfCheckResult(MapQualifier(qualifier), MapQualifier(qualifier).ToString().ToLowerInvariant(), domain, spf);
            }

            return new SpfCheckResult(SpfResult.Neutral, "neutral", domain, spf);
        }
        catch (Exception ex)
        {
            return new SpfCheckResult(SpfResult.TempError, "temperror: " + ex.Message, ExtractDomain(mailFrom), "");
        }
    }

    private static async Task<SpfCheckResult> CheckDomainAsync(IPAddress ip, string domain, CancellationToken ct)
    {
        var records = await TxtResolver.ResolveAsync(domain, ct);
        var spf = records.FirstOrDefault(x => x.StartsWith("v=spf1", StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(spf))
            return new SpfCheckResult(SpfResult.None, "none", domain, "");
        foreach (var raw in spf.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1))
        {
            var qualifier = raw[0] is '+' or '-' or '~' or '?' ? raw[0] : '+';
            var mech = qualifier == '+' ? raw : raw[1..];
            if (MatchesMechanism(ip, domain, mech))
                return new SpfCheckResult(MapQualifier(qualifier), MapQualifier(qualifier).ToString().ToLowerInvariant(), domain, spf);
        }
        return new SpfCheckResult(SpfResult.Neutral, "neutral", domain, spf);
    }

    private static bool MatchesMechanism(IPAddress ip, string domain, string mech)
    {
        if (mech.Equals("all", StringComparison.OrdinalIgnoreCase)) return true;
        if (mech.StartsWith("ip4:", StringComparison.OrdinalIgnoreCase) && ip.AddressFamily == AddressFamily.InterNetwork)
            return IpCidrMatch(ip, mech[4..]);
        if (mech.StartsWith("ip6:", StringComparison.OrdinalIgnoreCase) && ip.AddressFamily == AddressFamily.InterNetworkV6)
            return IpCidrMatch(ip, mech[4..]);
        if (mech.Equals("a", StringComparison.OrdinalIgnoreCase) || mech.StartsWith("a:", StringComparison.OrdinalIgnoreCase))
            return false; // DNS A mechanism can be added later; keep MVP deterministic.
        if (mech.Equals("mx", StringComparison.OrdinalIgnoreCase) || mech.StartsWith("mx:", StringComparison.OrdinalIgnoreCase))
            return false; // MX mechanism can be added later.
        return false;
    }

    private static bool IpCidrMatch(IPAddress ip, string cidr)
    {
        var parts = cidr.Split('/');
        if (!IPAddress.TryParse(parts[0], out var network)) return false;
        var ipBytes = ip.GetAddressBytes();
        var netBytes = network.GetAddressBytes();
        if (ipBytes.Length != netBytes.Length) return false;
        var bits = parts.Length > 1 && int.TryParse(parts[1], out var b) ? b : ipBytes.Length * 8;
        for (var i = 0; i < ipBytes.Length && bits > 0; i++)
        {
            var mask = bits >= 8 ? 255 : 255 << (8 - bits);
            if ((ipBytes[i] & mask) != (netBytes[i] & mask)) return false;
            bits -= 8;
        }
        return true;
    }

    private static SpfResult MapQualifier(char q) => q switch { '-' => SpfResult.Fail, '~' => SpfResult.SoftFail, '?' => SpfResult.Neutral, _ => SpfResult.Pass };
    private static string ExtractDomain(string value)
    {
        var addr = value.Trim().Trim('<', '>');
        var at = addr.LastIndexOf('@');
        return at >= 0 ? addr[(at + 1)..].Trim().Trim('.') : addr.Trim().Trim('.');
    }
}

internal static class DmarcHelper
{
    public static string BuildDnsRecord(string domain, string policy, string reportMailTo)
    {
        policy = string.IsNullOrWhiteSpace(policy) ? "quarantine" : policy;
        var rua = string.IsNullOrWhiteSpace(reportMailTo) ? "" : $"; rua=mailto:{reportMailTo}";
        return $"_dmarc.{domain} TXT \"v=DMARC1; p={policy}; adkim=s; aspf=s{rua}\"";
    }
}

internal static class BounceProcessor
{
    public static int CreateBounceReports(MailServerOptions options)
    {
        var failed = Path.Combine(options.QueuePath, "failed");
        var bounced = Path.Combine(options.QueuePath, "bounced");
        if (!Directory.Exists(failed)) return 0;
        Directory.CreateDirectory(bounced);
        var count = 0;
        foreach (var path in Directory.EnumerateFiles(failed, "*.json"))
        {
            QueueItem? item;
            try { item = JsonSerializer.Deserialize<QueueItem>(File.ReadAllText(path), JsonOptions.Default); }
            catch { continue; }
            if (item is null) continue;
            var reportPath = Path.Combine(bounced, Path.GetFileNameWithoutExtension(path) + ".eml");
            if (File.Exists(reportPath)) continue;
            var body = BuildBounce(options, item);
            File.WriteAllText(reportPath, body, Encoding.UTF8);
            count++;
        }
        return count;
    }

    private static string BuildBounce(MailServerOptions options, QueueItem item)
    {
        var id = $"<{Guid.NewGuid():N}@{options.HostName}>";
        return "From: Mail Delivery Subsystem <mailer-daemon@" + options.HostName + ">\r\n" +
               "To: <" + item.From + ">\r\n" +
               "Subject: Delivery failed: " + item.Recipient + "\r\n" +
               "Message-ID: " + id + "\r\n" +
               "Auto-Submitted: auto-replied\r\n" +
               "Content-Type: text/plain; charset=utf-8\r\n\r\n" +
               "Не удалось доставить письмо получателю: " + item.Recipient + "\r\n" +
               "Причина: " + item.LastError + "\r\n" +
               "Попыток: " + item.Attempts + "\r\n" +
               "Исходный MessageId: " + item.MessageId + "\r\n";
    }
}

internal static class TxtResolver
{
    public static async Task<IReadOnlyList<string>> ResolveAsync(string domain, CancellationToken ct)
    {
        foreach (var dnsServer in GetDnsServers())
        {
            try
            {
                var result = await QueryTxtAsync(dnsServer, domain, ct);
                if (result.Count > 0) return result;
            }
            catch { }
        }
        return [];
    }

    private static IEnumerable<IPAddress> GetDnsServers()
    {
        if (File.Exists("/etc/resolv.conf"))
        {
            foreach (var line in File.ReadLines("/etc/resolv.conf"))
            {
                var t = line.Trim();
                if (!t.StartsWith("nameserver ", StringComparison.OrdinalIgnoreCase)) continue;
                var value = t.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1);
                if (IPAddress.TryParse(value, out var ip)) yield return ip;
            }
        }
        yield return IPAddress.Parse("1.1.1.1");
        yield return IPAddress.Parse("8.8.8.8");
    }

    private static async Task<IReadOnlyList<string>> QueryTxtAsync(IPAddress dnsServer, string domain, CancellationToken ct)
    {
        using var udp = new UdpClient();
        udp.Connect(dnsServer, 53);
        var id = RandomNumberGenerator.GetInt32(0, ushort.MaxValue + 1);
        var query = BuildQuery((ushort)id, domain, 16);
        await udp.SendAsync(query, ct);
        var receiveTask = udp.ReceiveAsync(ct).AsTask();
        var completed = await Task.WhenAny(receiveTask, Task.Delay(TimeSpan.FromSeconds(5), ct));
        if (completed != receiveTask) throw new TimeoutException("DNS TXT query timeout");
        return ParseTxt(receiveTask.Result.Buffer, (ushort)id);
    }

    private static byte[] BuildQuery(ushort id, string domain, ushort type)
    {
        using var ms = new MemoryStream();
        WriteUInt16(ms, id); WriteUInt16(ms, 0x0100); WriteUInt16(ms, 1); WriteUInt16(ms, 0); WriteUInt16(ms, 0); WriteUInt16(ms, 0);
        foreach (var label in domain.Trim('.').Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var bytes = Encoding.ASCII.GetBytes(label); ms.WriteByte((byte)bytes.Length); ms.Write(bytes);
        }
        ms.WriteByte(0); WriteUInt16(ms, type); WriteUInt16(ms, 1); return ms.ToArray();
    }

    private static IReadOnlyList<string> ParseTxt(byte[] data, ushort expectedId)
    {
        if (data.Length < 12 || ReadUInt16(data, 0) != expectedId) return [];
        var qd = ReadUInt16(data, 4); var an = ReadUInt16(data, 6); var offset = 12;
        for (var i = 0; i < qd; i++) { ReadName(data, ref offset); offset += 4; }
        var result = new List<string>();
        for (var i = 0; i < an && offset < data.Length; i++)
        {
            ReadName(data, ref offset);
            if (offset + 10 > data.Length) break;
            var type = ReadUInt16(data, offset); offset += 2;
            var cls = ReadUInt16(data, offset); offset += 2;
            offset += 4;
            var rdLength = ReadUInt16(data, offset); offset += 2;
            var end = offset + rdLength;
            if (type == 16 && cls == 1 && end <= data.Length)
            {
                var sb = new StringBuilder();
                while (offset < end)
                {
                    var len = data[offset++];
                    if (offset + len > end) break;
                    sb.Append(Encoding.ASCII.GetString(data, offset, len));
                    offset += len;
                }
                result.Add(sb.ToString());
            }
            offset = end;
        }
        return result;
    }

    private static string ReadName(byte[] data, ref int offset)
    {
        var labels = new List<string>(); var jumped = false; var originalOffset = offset; var jumps = 0;
        while (offset < data.Length)
        {
            var len = data[offset++]; if (len == 0) break;
            if ((len & 0xC0) == 0xC0)
            {
                if (offset >= data.Length) break;
                var pointer = ((len & 0x3F) << 8) | data[offset++];
                if (!jumped) originalOffset = offset; offset = pointer; jumped = true; if (++jumps > 20) break; continue;
            }
            if (offset + len > data.Length) break;
            labels.Add(Encoding.ASCII.GetString(data, offset, len)); offset += len;
        }
        if (jumped) offset = originalOffset;
        return string.Join('.', labels) + ".";
    }
    private static ushort ReadUInt16(byte[] data, int offset) => (ushort)((data[offset] << 8) | data[offset + 1]);
    private static void WriteUInt16(Stream stream, int value) { stream.WriteByte((byte)((value >> 8) & 0xff)); stream.WriteByte((byte)(value & 0xff)); }
}

internal sealed class CampaignService(AppConfig config, UserStore users, QueueStore queue)
{
    private readonly MailServerOptions _options = config.MailServer;
    public void CreateSampleCampaign()
    {
        Directory.CreateDirectory(_options.CampaignsPath); Directory.CreateDirectory(_options.TemplatesPath);
        var template = Path.Combine(_options.TemplatesPath, "sample.html");
        var campaign = Path.Combine(_options.CampaignsPath, "sample.json");
        var subscribers = Path.Combine(_options.CampaignsPath, "sample-subscribers.csv");
        if (!File.Exists(template)) File.WriteAllText(template, "<h1>Привет, {Name}!</h1><p>Это тестовая рассылка GH.MailServer.</p><p><a href=\"{UnsubscribeUrl}\">Отписаться</a></p>", Encoding.UTF8);
        if (!File.Exists(subscribers)) File.WriteAllText(subscribers, "Email,Name,Consent\r\ntest@local.test,Тестовый пользователь,true\r\n", Encoding.UTF8);
        if (!File.Exists(campaign)) File.WriteAllText(campaign, JsonSerializer.Serialize(new CampaignDefinition { Id = "sample", From = users.Users.FirstOrDefault()?.Email ?? "admin@local.test", Subject = "Тестовая рассылка", TemplateFile = template, SubscribersFile = subscribers, UnsubscribeBaseUrl = "https://example.local/unsubscribe" }, JsonOptions.Default), Encoding.UTF8);
    }
    public async Task<int> EnqueueCampaignAsync(string id, CancellationToken ct)
    {
        var path = Path.Combine(_options.CampaignsPath, id + ".json");
        if (!File.Exists(path)) throw new FileNotFoundException("Campaign not found", path);
        var campaign = JsonSerializer.Deserialize<CampaignDefinition>(await File.ReadAllTextAsync(path, ct), JsonOptions.Default)!;
        var template = await File.ReadAllTextAsync(campaign.TemplateFile, ct);
        var suppressed = File.Exists(_options.SuppressionListPath) ? File.ReadAllLines(_options.SuppressionListPath).Select(x => x.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase) : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var count = 0;
        foreach (var s in SubscriberCsv.Read(campaign.SubscribersFile))
        {
            if (!s.Consent || suppressed.Contains(s.Email)) continue;
            var body = template.Replace("{Name}", WebUtility.HtmlEncode(s.Name)).Replace("{Email}", WebUtility.HtmlEncode(s.Email)).Replace("{UnsubscribeUrl}", campaign.UnsubscribeBaseUrl + "?email=" + WebUtility.UrlEncode(s.Email));
            var eml = new ReceivedMessage { From = campaign.From, To = [s.Email], RawBody = $"From: <{campaign.From}>\r\nTo: <{s.Email}>\r\nSubject: {campaign.Subject}\r\nMIME-Version: 1.0\r\nContent-Type: text/html; charset=utf-8\r\nList-Unsubscribe: <{campaign.UnsubscribeBaseUrl}?email={WebUtility.UrlEncode(s.Email)}>\r\n\r\n{body}\r\n", HostName = _options.HostName };
            await queue.EnqueueAsync(eml, [s.Email], ct); count++;
        }
        return count;
    }
}

internal sealed class CampaignDefinition
{
    public string Id { get; set; } = "";
    public string From { get; set; } = "";
    public string Subject { get; set; } = "";
    public string TemplateFile { get; set; } = "";
    public string SubscribersFile { get; set; } = "";
    public string UnsubscribeBaseUrl { get; set; } = "";
}
internal sealed record Subscriber(string Email, string Name, bool Consent);
internal static class SubscriberCsv
{
    public static IEnumerable<Subscriber> Read(string path)
    {
        foreach (var line in File.ReadLines(path).Skip(1))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var p = line.Split(',');
            if (p.Length < 3) continue;
            yield return new Subscriber(p[0].Trim(), p[1].Trim(), bool.TryParse(p[2].Trim(), out var b) && b);
        }
    }
}

internal static class SeedFiles
{
    public static void Ensure(AppConfig config)
    {
        if (!File.Exists(config.MailServer.UsersPath)) WriteUsers(config.MailServer.UsersPath, config.MailServer.AllowedDomains);
        if (!File.Exists(config.MailServer.SuppressionListPath)) File.WriteAllText(config.MailServer.SuppressionListPath, "# one email per line\r\n", Encoding.UTF8);
    }
    public static void WriteUsers(string path, List<string> domains)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);
        var domain = domains.FirstOrDefault() ?? "local.test";
        var data = new UsersFile { Users = [new LocalUser { Login = "admin", Domain = domain, Password = "123456", Role = "admin" }, new LocalUser { Login = "test", Domain = domain, Password = "123456", Role = "user" }] };
        File.WriteAllText(path, JsonSerializer.Serialize(data, JsonOptions.Default), Encoding.UTF8);
    }
}

internal static class JsonOptions { public static readonly JsonSerializerOptions Default = new() { PropertyNameCaseInsensitive = true, WriteIndented = true }; }
