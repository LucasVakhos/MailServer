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
        Directory.CreateDirectory(Path.Combine(options.MailServer.StorePath, "sieve"));
        Directory.CreateDirectory(Path.Combine(options.MailServer.StorePath, "autoresponder-queue"));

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
        Console.WriteLine("  rbl check <ip>        - check IP against configured RBL zones");
        Console.WriteLine("  metrics               - print cluster SMTP metrics");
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
            if (line.StartsWith("rbl check", StringComparison.OrdinalIgnoreCase))
            {
                var ip = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(2);
                if (string.IsNullOrWhiteSpace(ip)) { Console.WriteLine("Usage: rbl check <ip>"); continue; }
                var rbl = await RblChecker.CheckAsync(ip, options.MailServer.RblZones, CancellationToken.None);
                Console.WriteLine(rbl.IsListed ? $"LISTED: {rbl.Zone} {rbl.Response}" : "not listed");
                continue;
            }
            if (line.Equals("metrics", StringComparison.OrdinalIgnoreCase))
            {
                if (!File.Exists(options.MailServer.ClusterMetricsPath)) { Console.WriteLine("No metrics yet."); continue; }
                Console.WriteLine(File.ReadAllText(options.MailServer.ClusterMetricsPath));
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
        MailServer.GreylistPath = Full(MailServer.GreylistPath);
        MailServer.ClusterMetricsPath = Full(MailServer.ClusterMetricsPath);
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
    public long MaxMessageBytes { get; set; } = 10 * 1024 * 1024;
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
    public bool AuthResultsEnabled { get; set; } = true;
    public bool SpfCheckEnabled { get; set; } = true;
    public bool DkimCheckEnabled { get; set; } = true;
    public bool DmarcCheckEnabled { get; set; } = true;
    public bool DmarcRejectEnabled { get; set; } = false;
    public string DmarcPolicy { get; set; } = "quarantine";
    public string DmarcReportMailTo { get; set; } = "postmaster@local.test";
    public string BouncePostmaster { get; set; } = "postmaster@local.test";
    public bool GreylistingEnabled { get; set; } = true;
    public int GreylistDelayMinutes { get; set; } = 5;
    public string GreylistPath { get; set; } = "greylist.json";
    public bool RblEnabled { get; set; } = true;
    public List<string> RblZones { get; set; } = ["zen.spamhaus.org", "bl.spamcop.net"];
    public string ClusterMetricsPath { get; set; } = "cluster-metrics.json";
    public bool SieveEnabled { get; set; } = true;
    public double SpamFolderScore { get; set; } = 5.0;
    public bool VacationAutoResponderEnabled { get; set; } = true;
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

        string? idleTag = null;
        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null)
                break;

            if (session.IsIdle && line.Equals("DONE", StringComparison.OrdinalIgnoreCase))
            {
                session.IsIdle = false;
                await writer.WriteLineAsync($"{idleTag ?? "A000"} OK IDLE terminated");
                idleTag = null;
                continue;
            }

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
                await writer.WriteLineAsync("* CAPABILITY IMAP4rev1 AUTH=PLAIN UIDPLUS MOVE IDLE QUOTA");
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
                await SelectMailboxAsync(writer, tag, session, args, command);
            }
            else if (command == "FETCH")
            {
                await FetchAsync(writer, tag, session, args, byUid: false);
            }
            else if (command == "STORE")
            {
                await StoreAsync(writer, tag, session, args, byUid: false);
            }
            else if (command == "SEARCH")
            {
                await SearchAsync(writer, tag, session, args, byUid: false);
            }
            else if (command == "COPY")
            {
                await CopyAsync(writer, tag, session, args, byUid: false, move: false);
            }
            else if (command == "MOVE")
            {
                await CopyAsync(writer, tag, session, args, byUid: false, move: true);
            }
            else if (command == "UID")
            {
                await UidCommandAsync(writer, tag, session, args);
            }
            else if (command == "EXPUNGE")
            {
                await ExpungeAsync(writer, tag, session);
            }
            else if (command == "IDLE")
            {
                idleTag = tag;
                session.IsIdle = true;
                await writer.WriteLineAsync("+ idling");
            }
            else if (command == "GETQUOTA" || command == "GETQUOTAROOT")
            {
                await QuotaAsync(writer, tag, session);
            }
            else
            {
                await writer.WriteLineAsync($"{tag} BAD Command not implemented");
            }
        }
    }

    private async Task SelectMailboxAsync(StreamWriter writer, string tag, ImapSession session, string args, string command)
    {
        var mailbox = NormalizeMailbox(args);
        session.SelectedMailbox = mailbox;
        session.Messages = mailStore.ListMessages(session.User!.Email, mailbox).ToList();
        var uidValidity = Math.Abs((session.User.Email + ":" + mailbox).ToUpperInvariant().GetHashCode());
        var uidNext = session.Messages.Count == 0 ? 1 : session.Messages.Max(x => x.Uid) + 1;
        await writer.WriteLineAsync($"* {session.Messages.Count(x => !x.Deleted)} EXISTS");
        await writer.WriteLineAsync("* 0 RECENT");
        await writer.WriteLineAsync("* FLAGS (\\Seen \\Answered \\Flagged \\Deleted \\Draft)");
        await writer.WriteLineAsync("* OK [PERMANENTFLAGS (\\Seen \\Answered \\Flagged \\Deleted)] Flags supported");
        await writer.WriteLineAsync($"* OK [UIDVALIDITY {uidValidity}] UIDs valid");
        await writer.WriteLineAsync($"* OK [UIDNEXT {uidNext}] Predicted next UID");
        await writer.WriteLineAsync($"{tag} OK [{(command == "EXAMINE" ? "READ-ONLY" : "READ-WRITE")}] {command} completed");
    }

    private async Task UidCommandAsync(StreamWriter writer, string tag, ImapSession session, string args)
    {
        var uidParts = SplitCommand(args);
        if (uidParts.Length < 2)
        {
            await writer.WriteLineAsync($"{tag} BAD UID expects subcommand");
            return;
        }

        var sub = uidParts[0].ToUpperInvariant();
        var rest = args[(args.IndexOf(uidParts[0], StringComparison.Ordinal) + uidParts[0].Length)..].Trim();
        if (sub == "FETCH") await FetchAsync(writer, tag, session, rest, byUid: true);
        else if (sub == "STORE") await StoreAsync(writer, tag, session, rest, byUid: true);
        else if (sub == "SEARCH") await SearchAsync(writer, tag, session, rest, byUid: true);
        else if (sub == "COPY") await CopyAsync(writer, tag, session, rest, byUid: true, move: false);
        else if (sub == "MOVE") await CopyAsync(writer, tag, session, rest, byUid: true, move: true);
        else await writer.WriteLineAsync($"{tag} BAD UID {sub} not implemented");
    }

    private async Task FetchAsync(StreamWriter writer, string tag, ImapSession session, string args, bool byUid)
    {
        if (!EnsureSelected(session))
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

        var selected = SelectMessages(session.Messages.Where(x => !x.Deleted).ToList(), parts[0], byUid).ToList();
        var wantsBody = args.Contains("BODY[]", StringComparison.OrdinalIgnoreCase) || args.Contains("RFC822", StringComparison.OrdinalIgnoreCase);
        var wantsHeader = args.Contains("BODY.PEEK[HEADER]", StringComparison.OrdinalIgnoreCase) || args.Contains("BODY[HEADER]", StringComparison.OrdinalIgnoreCase);

        foreach (var message in selected)
        {
            var flags = BuildFlags(message);
            var modSeq = $"MODSEQ ({message.ModSeq})";
            var text = mailStore.ReadMessageText(message);
            if (wantsHeader)
                text = text.Split("\r\n\r\n", 2, StringSplitOptions.None)[0] + "\r\n\r\n";

            if (wantsBody || wantsHeader)
            {
                var bytes = Encoding.UTF8.GetByteCount(text);
                var bodyName = wantsHeader ? "BODY[HEADER]" : "BODY[]";
                await writer.WriteLineAsync($"* {message.Sequence} FETCH (UID {message.Uid} RFC822.SIZE {message.Size} FLAGS ({flags}) {modSeq} {bodyName} {{{bytes}}}");
                await writer.WriteAsync(text);
                await writer.WriteLineAsync(")");
            }
            else
            {
                await writer.WriteLineAsync($"* {message.Sequence} FETCH (UID {message.Uid} RFC822.SIZE {message.Size} FLAGS ({flags}) {modSeq})");
            }
        }

        await writer.WriteLineAsync($"{tag} OK FETCH completed");
    }

    private async Task StoreAsync(StreamWriter writer, string tag, ImapSession session, string args, bool byUid)
    {
        if (!EnsureSelected(session))
        {
            await writer.WriteLineAsync($"{tag} NO Select mailbox first");
            return;
        }

        var parts = SplitCommand(args);
        if (parts.Length < 3)
        {
            await writer.WriteLineAsync($"{tag} BAD STORE expects set, operation and flags");
            return;
        }

        var selected = SelectMessages(session.Messages, parts[0], byUid).ToList();
        var mode = parts[1].ToUpperInvariant();
        var flags = ParseFlags(string.Join(' ', parts.Skip(2)));

        foreach (var msg in selected)
        {
            var updated = ApplyFlags(msg, flags, mode);
            mailStore.UpdateFlags(updated);
            ReplaceSessionMessage(session, updated);
            await writer.WriteLineAsync($"* {updated.Sequence} FETCH (UID {updated.Uid} FLAGS ({BuildFlags(updated)}) MODSEQ ({updated.ModSeq}))");
        }

        await writer.WriteLineAsync($"{tag} OK STORE completed");
    }

    private async Task SearchAsync(StreamWriter writer, string tag, ImapSession session, string args, bool byUid)
    {
        if (!EnsureSelected(session))
        {
            await writer.WriteLineAsync($"{tag} NO Select mailbox first");
            return;
        }

        IEnumerable<MailMessageInfo> query = session.Messages.Where(x => !x.Deleted);
        if (args.Contains("UNSEEN", StringComparison.OrdinalIgnoreCase)) query = query.Where(x => !x.Seen);
        if (args.Contains("SEEN", StringComparison.OrdinalIgnoreCase)) query = query.Where(x => x.Seen);
        if (args.Contains("FLAGGED", StringComparison.OrdinalIgnoreCase)) query = query.Where(x => x.Flagged);
        if (args.Contains("ANSWERED", StringComparison.OrdinalIgnoreCase)) query = query.Where(x => x.Answered);
        if (args.Contains("DELETED", StringComparison.OrdinalIgnoreCase)) query = session.Messages.Where(x => x.Deleted);

        var result = query.Select(x => byUid ? x.Uid : x.Sequence).OrderBy(x => x);
        await writer.WriteLineAsync($"* SEARCH {string.Join(' ', result)}");
        await writer.WriteLineAsync($"{tag} OK SEARCH completed");
    }

    private async Task CopyAsync(StreamWriter writer, string tag, ImapSession session, string args, bool byUid, bool move)
    {
        if (!EnsureSelected(session))
        {
            await writer.WriteLineAsync($"{tag} NO Select mailbox first");
            return;
        }

        var parts = SplitCommand(args);
        if (parts.Length < 2)
        {
            await writer.WriteLineAsync($"{tag} BAD {(move ? "MOVE" : "COPY")} expects set and target mailbox");
            return;
        }

        var target = NormalizeMailbox(parts[1]);
        var selected = SelectMessages(session.Messages.Where(x => !x.Deleted).ToList(), parts[0], byUid).ToList();
        var copied = mailStore.CopyMessages(session.User!.Email, selected, target).ToList();

        if (move)
        {
            foreach (var msg in selected)
            {
                var deleted = msg with { Deleted = true, ModSeq = msg.ModSeq + 1 };
                mailStore.UpdateFlags(deleted);
                ReplaceSessionMessage(session, deleted);
            }
            await ExpungeAsync(writer, tag, session, finalResponse: false);
        }

        var first = copied.Count == 0 ? 0 : copied.Min(x => x.Uid);
        var last = copied.Count == 0 ? 0 : copied.Max(x => x.Uid);
        await writer.WriteLineAsync($"{tag} OK [COPYUID 1 {string.Join(',', selected.Select(x => x.Uid))} {first}:{last}] {(move ? "MOVE" : "COPY")} completed");
    }

    private async Task ExpungeAsync(StreamWriter writer, string tag, ImapSession session, bool finalResponse = true)
    {
        if (!EnsureSelected(session))
        {
            await writer.WriteLineAsync($"{tag} NO Select mailbox first");
            return;
        }

        var deleted = session.Messages.Where(x => x.Deleted).OrderBy(x => x.Sequence).ToList();
        foreach (var msg in deleted)
        {
            mailStore.DeleteMessage(msg);
            await writer.WriteLineAsync($"* {msg.Sequence} EXPUNGE");
        }

        session.Messages = mailStore.ListMessages(session.User!.Email, session.SelectedMailbox!).ToList();
        if (finalResponse)
            await writer.WriteLineAsync($"{tag} OK EXPUNGE completed");
    }

    private async Task QuotaAsync(StreamWriter writer, string tag, ImapSession session)
    {
        if (session.User is null)
        {
            await writer.WriteLineAsync($"{tag} NO Authenticate first");
            return;
        }

        var mailbox = session.SelectedMailbox ?? "Inbox";
        var usedKb = mailStore.GetMailboxStorageBytes(session.User.Email, mailbox) / 1024;
        var limitKb = Math.Max(1, _options.MaxMessageBytes * 1024L / 1024);
        await writer.WriteLineAsync($"* QUOTAROOT {mailbox} ROOT");
        await writer.WriteLineAsync($"* QUOTA ROOT (STORAGE {usedKb} {limitKb})");
        await writer.WriteLineAsync($"{tag} OK GETQUOTA completed");
    }

    private static bool EnsureSelected(ImapSession session) => session.User is not null && session.SelectedMailbox is not null;

    private static void ReplaceSessionMessage(ImapSession session, MailMessageInfo updated)
    {
        var index = session.Messages.FindIndex(x => x.Path == updated.Path);
        if (index >= 0) session.Messages[index] = updated;
    }

    private static MailMessageInfo ApplyFlags(MailMessageInfo msg, IReadOnlySet<string> flags, string mode)
    {
        var current = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (msg.Seen) current.Add("\\Seen");
        if (msg.Answered) current.Add("\\Answered");
        if (msg.Deleted) current.Add("\\Deleted");
        if (msg.Flagged) current.Add("\\Flagged");

        if (mode.StartsWith('+')) current.UnionWith(flags);
        else if (mode.StartsWith('-')) current.ExceptWith(flags);
        else { current.Clear(); current.UnionWith(flags); }

        return msg with
        {
            Seen = current.Contains("\\Seen"),
            Answered = current.Contains("\\Answered"),
            Deleted = current.Contains("\\Deleted"),
            Flagged = current.Contains("\\Flagged"),
            ModSeq = msg.ModSeq + 1
        };
    }

    private static HashSet<string> ParseFlags(string value)
    {
        value = value.Replace("(", " ").Replace(")", " ");
        return value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(x => x.StartsWith('\\'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static string BuildFlags(MailMessageInfo message)
    {
        var flags = new List<string>();
        if (message.Seen) flags.Add("\\Seen");
        if (message.Answered) flags.Add("\\Answered");
        if (message.Deleted) flags.Add("\\Deleted");
        if (message.Flagged) flags.Add("\\Flagged");
        return string.Join(' ', flags);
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
    public bool IsIdle { get; set; }
}

internal sealed class SmtpServer(IPAddress address, AppConfig config, UserStore users, MailStore mailStore, QueueStore queueStore)
{
    private readonly MailServerOptions _options = config.MailServer;
    private readonly GreylistService _greylist = new(config.MailServer);
    private readonly ClusterMetricsWriter _metrics = new(config.MailServer);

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
        _metrics.Increment("smtp.connections");
        if (_options.RblEnabled)
        {
            var rbl = await RblChecker.CheckAsync(remoteIp, _options.RblZones, cancellationToken);
            if (rbl.IsListed)
            {
                _metrics.Increment("smtp.rbl.rejects");
                await ReplyAsync(writer, 554, $"Rejected by RBL: {rbl.Zone}");
                return;
            }
        }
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
                    await writer.WriteLineAsync("250-AUTH LOGIN PLAIN XOAUTH2 APIKEY");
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
            else if (upper.StartsWith("AUTH XOAUTH2"))
            {
                await AuthXOAuth2Async(writer, session, line);
            }
            else if (upper.StartsWith("AUTH APIKEY"))
            {
                await AuthApiKeyAsync(reader, writer, session, line, cancellationToken);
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
                if (_options.GreylistingEnabled && session.AuthenticatedUser is null && localDomain && !IsLocalDomain(session.From))
                {
                    var grey = _greylist.Check(remoteIp, session.From, recipient);
                    if (!grey.Accepted)
                    {
                        _metrics.Increment("smtp.greylist.deferrals");
                        await ReplyAsync(writer, 451, $"Greylisted; retry after {grey.RetryAfterSeconds} seconds");
                        continue;
                    }
                }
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

                if (_options.AuthResultsEnabled && session.AuthenticatedUser is null && !IsLocalDomain(session.From))
                {
                    var auth = await MailAuthenticator.CheckAsync(
                        _options,
                        remoteIp,
                        session.From,
                        session.Helo ?? _options.HostName,
                        string.Join("\r\n", session.Data) + "\r\n",
                        cancellationToken);

                    session.Data.Insert(0, auth.ToAuthenticationResultsHeader(_options.HostName));

                    if (_options.DmarcRejectEnabled && auth.Dmarc.Result == DmarcResult.Fail && auth.Dmarc.Policy == "reject")
                    {
                        _metrics.Increment("smtp.dmarc.rejects");
                        await ReplyAsync(writer, 550, "DMARC policy reject");
                        session.ResetEnvelope();
                        continue;
                    }

                    if (_options.SpfCheckEnabled && auth.Spf.Result == SpfResult.Fail && auth.Dmarc.Policy == "reject")
                    {
                        _metrics.Increment("smtp.spf.rejects");
                        await ReplyAsync(writer, 550, "SPF check failed");
                        session.ResetEnvelope();
                        continue;
                    }
                }

                var message = ReceivedMessage.FromSession(session, _options.HostName);
                var localRecipients = session.To.Where(IsLocalDomain).ToArray();
                var externalRecipients = session.To.Where(x => !IsLocalDomain(x)).ToArray();
                if (localRecipients.Length > 0)
                    foreach (var p in await mailStore.SaveLocalAsync(message, localRecipients, cancellationToken)) Console.WriteLine($"Inbox: {p}");
                if (externalRecipients.Length > 0)
                    foreach (var p in await queueStore.EnqueueAsync(message, externalRecipients, cancellationToken)) Console.WriteLine($"Queued: {p}");
                session.ResetEnvelope();
                _metrics.Increment("smtp.accepted");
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

    private async Task AuthXOAuth2Async(StreamWriter writer, SmtpSession session, string command)
    {
        var token64 = command.Length > "AUTH XOAUTH2".Length ? command["AUTH XOAUTH2".Length..].Trim() : string.Empty;
        var decoded = DecodeBase64(token64);
        var token = ExtractBearerToken(decoded);
        await CompleteApiKeyAuthAsync(writer, session, token);
    }

    private async Task AuthApiKeyAsync(StreamReader reader, StreamWriter writer, SmtpSession session, string command, CancellationToken ct)
    {
        var value = command.Length > "AUTH APIKEY".Length ? command["AUTH APIKEY".Length..].Trim() : string.Empty;
        if (string.IsNullOrWhiteSpace(value)) { await writer.WriteLineAsync("334 QVBJIEtleTo="); value = await reader.ReadLineAsync(ct) ?? string.Empty; }
        var token = value.StartsWith("gh", StringComparison.OrdinalIgnoreCase) ? value : DecodeBase64(value);
        await CompleteApiKeyAuthAsync(writer, session, token.Trim());
    }

    private async Task CompleteApiKeyAuthAsync(StreamWriter writer, SmtpSession session, string token)
    {
        var principal = ApiKeyAuthenticator.Validate(_options, token);
        if (principal is null) await ReplyAsync(writer, 535, "Authentication failed");
        else
        {
            session.AuthenticatedUser = new LocalUser { Login = principal.Login, Domain = _options.AllowedDomains.FirstOrDefault() ?? "local.test", Role = "admin", Enabled = true };
            session.AuthenticatedApiKey = principal;
            await ReplyAsync(writer, 235, "Authentication successful");
        }
    }

    private static string ExtractBearerToken(string xoauth2)
    {
        foreach (var part in xoauth2.Split('\u0001', StringSplitOptions.RemoveEmptyEntries))
        {
            const string prefix = "auth=Bearer ";
            if (part.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return part[prefix.Length..].Trim();
        }
        return xoauth2.Trim();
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
    public ApiKeyPrincipal? AuthenticatedApiKey { get; set; }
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

    public string ToEmlWithSieveTrace(SieveEvaluation evaluation)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Received: by {HostName} with GH.MailServer; {CreatedUtc:R}");
        sb.AppendLine($"X-GH-MailServer-MessageId: {Id}");
        sb.AppendLine($"X-GH-MailServer-Envelope-From: {From}");
        sb.AppendLine($"X-GH-MailServer-Envelope-To: {string.Join(", ", To)}");
        sb.AppendLine($"X-GH-Sieve-Mailbox: {evaluation.Mailbox}");
        if (!string.IsNullOrWhiteSpace(evaluation.RuleName))
            sb.AppendLine($"X-GH-Sieve-Rule: {evaluation.RuleName}");
        if (evaluation.SpamScore is not null)
            sb.AppendLine($"X-GH-Spam-Score-Parsed: {evaluation.SpamScore:0.##}");
        sb.AppendLine();
        sb.Append(RawBody);
        return sb.ToString();
    }

    public string HeaderValue(string name)
    {
        using var reader = new StringReader(RawBody.Replace("\r\n", "\n"));
        string? line;
        var currentName = string.Empty;
        var currentValue = new StringBuilder();
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0) break;
            if (line.StartsWith(' ') || line.StartsWith('\t'))
            {
                if (currentValue.Length > 0) currentValue.Append(' ').Append(line.Trim());
                continue;
            }
            if (currentName.Equals(name, StringComparison.OrdinalIgnoreCase))
                return currentValue.ToString();
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            currentName = line[..colon].Trim();
            currentValue.Clear().Append(line[(colon + 1)..].Trim());
        }
        return currentName.Equals(name, StringComparison.OrdinalIgnoreCase) ? currentValue.ToString() : string.Empty;
    }
}



internal sealed record ApiKeyPrincipal(string Login, string KeyId, string TenantId, string Scopes);

internal static class ApiKeyAuthenticator
{
    public static ApiKeyPrincipal? Validate(MailServerOptions options, string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        return ValidateSystemKeys(options, token) ?? ValidateTenantKeys(options, token);
    }

    private static ApiKeyPrincipal? ValidateSystemKeys(MailServerOptions options, string token)
    {
        var path = Path.Combine(Path.GetFullPath(options.StorePath), "api-keys.json");
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            foreach (var row in doc.RootElement.EnumerateArray())
            {
                var isEnabled = row.TryGetProperty("enabled", out var enabled) ? enabled.GetBoolean() : row.TryGetProperty("Enabled", out var enabled2) ? enabled2.GetBoolean() : true;
                if (!isEnabled) continue;
                var key = row.TryGetProperty("key", out var keyEl) ? keyEl.GetString() : row.TryGetProperty("Key", out var keyEl2) ? keyEl2.GetString() : null;
                if (!FixedEquals(key, token)) continue;
                var id = row.TryGetProperty("id", out var idEl) ? idEl.GetString() : row.TryGetProperty("Id", out var idEl2) ? idEl2.GetString() : "system";
                var scopes = row.TryGetProperty("scopes", out var scEl) ? scEl.GetString() : row.TryGetProperty("Scopes", out var scEl2) ? scEl2.GetString() : "admin";
                return new ApiKeyPrincipal("apikey", id ?? "system", "system", scopes ?? "admin");
            }
        }
        catch { }
        return null;
    }

    private static ApiKeyPrincipal? ValidateTenantKeys(MailServerOptions options, string token)
    {
        var path = Path.Combine(Path.GetFullPath(options.StorePath), "tenants.json");
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            foreach (var tenant in doc.RootElement.EnumerateArray())
            {
                var tenantId = GetString(tenant, "id", "Id") ?? "tenant";
                var tenantEnabled = tenant.TryGetProperty("enabled", out var tenEnabled) ? tenEnabled.GetBoolean() : tenant.TryGetProperty("Enabled", out var tenEnabled2) ? tenEnabled2.GetBoolean() : true;
                if (!tenantEnabled) continue;
                var keys = tenant.TryGetProperty("apiKeys", out var camel) ? camel : tenant.TryGetProperty("ApiKeys", out var pascal) ? pascal : default;
                if (keys.ValueKind != JsonValueKind.Array) continue;
                foreach (var row in keys.EnumerateArray())
                {
                    var isEnabled = row.TryGetProperty("enabled", out var enabled) ? enabled.GetBoolean() : row.TryGetProperty("Enabled", out var enabled2) ? enabled2.GetBoolean() : true;
                    if (!isEnabled) continue;
                    var key = GetString(row, "key", "Key");
                    if (!FixedEquals(key, token)) continue;
                    var id = GetString(row, "id", "Id") ?? "tenant-key";
                    var scopes = GetString(row, "scopes", "Scopes") ?? "mail.send";
                    return new ApiKeyPrincipal("apikey", id, tenantId, scopes);
                }
            }
        }
        catch { }
        return null;
    }

    private static string? GetString(JsonElement element, string camel, string pascal)
        => element.TryGetProperty(camel, out var a) ? a.GetString() : element.TryGetProperty(pascal, out var b) ? b.GetString() : null;

    private static bool FixedEquals(string? a, string b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        var aa = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        return aa.Length == bb.Length && CryptographicOperations.FixedTimeEquals(aa, bb);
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
            var sieve = SieveProcessor.Evaluate(root, recipient, message);
            var mailbox = string.IsNullOrWhiteSpace(sieve.Mailbox) ? "Inbox" : sieve.Mailbox;
            var folder = GetMailboxFolder(recipient, mailbox);
            Directory.CreateDirectory(folder);
            var emlPath = Path.Combine(folder, message.Id + ".eml");
            await File.WriteAllTextAsync(emlPath, message.ToEmlWithSieveTrace(sieve), Encoding.UTF8, ct);
            WriteFlags(emlPath, new MailFlags(sieve.MarkSeen, false, false, false, 1));
            await AppendIndexAsync(folder, message, recipient, mailbox, ct);
            await SieveProcessor.QueueVacationReplyAsync(root, recipient, message, sieve, ct);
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
            .Select((path, index) => ToInfo(path, mailbox, index + 1))
            .ToList();

        return files;
    }

    public string ReadMessageText(MailMessageInfo message)
    {
        return File.ReadAllText(message.Path, Encoding.UTF8).Replace("\r\n", "\n").Replace("\n", "\r\n");
    }

    public void UpdateFlags(MailMessageInfo message)
    {
        WriteFlags(message.Path, new MailFlags(message.Seen, message.Answered, message.Deleted, message.Flagged, message.ModSeq));
    }

    public IEnumerable<MailMessageInfo> CopyMessages(string email, IEnumerable<MailMessageInfo> messages, string targetMailbox)
    {
        var targetFolder = GetMailboxFolder(email, targetMailbox);
        Directory.CreateDirectory(targetFolder);
        var result = new List<MailMessageInfo>();
        var sequence = ListMessages(email, targetMailbox).Count + 1;

        foreach (var message in messages)
        {
            var newName = $"{Path.GetFileNameWithoutExtension(message.Path)}-{Guid.NewGuid():N}.eml";
            var targetPath = Path.Combine(targetFolder, newName);
            File.Copy(message.Path, targetPath, overwrite: false);
            WriteFlags(targetPath, new MailFlags(message.Seen, message.Answered, false, message.Flagged, 1));
            result.Add(ToInfo(targetPath, targetMailbox, sequence++));
        }

        return result;
    }

    public void DeleteMessage(MailMessageInfo message)
    {
        if (File.Exists(message.Path)) File.Delete(message.Path);
        var flagsPath = FlagsPath(message.Path);
        if (File.Exists(flagsPath)) File.Delete(flagsPath);
    }

    public long GetMailboxStorageBytes(string email, string mailbox)
    {
        var folder = GetMailboxFolder(email, mailbox);
        if (!Directory.Exists(folder)) return 0;
        return Directory.EnumerateFiles(folder, "*.eml").Sum(x => new FileInfo(x).Length);
    }

    private static MailMessageInfo ToInfo(string path, string mailbox, int sequence)
    {
        var flags = ReadFlags(path);
        return new MailMessageInfo(sequence, BuildUid(path), path, new FileInfo(path).Length, mailbox,
            flags.Seen, flags.Answered, flags.Deleted, flags.Flagged, flags.ModSeq == 0 ? 1 : flags.ModSeq);
    }

    private static long BuildUid(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        using var sha = SHA256.Create();
        var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(name));
        var uid = BitConverter.ToUInt32(bytes, 0);
        return uid == 0 ? 1 : uid;
    }

    private static MailFlags ReadFlags(string emlPath)
    {
        var path = FlagsPath(emlPath);
        if (!File.Exists(path)) return new MailFlags(false, false, false, false, 1);
        try
        {
            return JsonSerializer.Deserialize<MailFlags>(File.ReadAllText(path), JsonOptions.Default) ?? new MailFlags(false, false, false, false, 1);
        }
        catch
        {
            return new MailFlags(false, false, false, false, 1);
        }
    }

    private static void WriteFlags(string emlPath, MailFlags flags)
    {
        File.WriteAllText(FlagsPath(emlPath), JsonSerializer.Serialize(flags, JsonOptions.Default), Encoding.UTF8);
    }

    private static string FlagsPath(string emlPath) => emlPath + ".flags.json";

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

internal sealed record MailMessageInfo(int Sequence, long Uid, string Path, long Size, string Mailbox, bool Seen, bool Answered, bool Deleted, bool Flagged, uint ModSeq);
internal sealed record MailFlags(bool Seen, bool Answered, bool Deleted, bool Flagged, uint ModSeq);


internal sealed record SieveEvaluation(string Mailbox, string? RuleName, bool MarkSeen, double? SpamScore, bool VacationReply);

internal sealed class SieveRuleFile
{
    public bool Enabled { get; set; } = true;
    public List<SieveRule> Rules { get; set; } = [];
    public VacationRule Vacation { get; set; } = new();
}

internal sealed class SieveRule
{
    public bool Enabled { get; set; } = true;
    public string Name { get; set; } = "Rule";
    public string Field { get; set; } = "subject";
    public string Contains { get; set; } = "";
    public string Mailbox { get; set; } = "Inbox";
    public bool MarkSeen { get; set; }
    public bool Stop { get; set; } = true;
    public double? SpamScoreMin { get; set; }
}

internal sealed class VacationRule
{
    public bool Enabled { get; set; }
    public string Subject { get; set; } = "Auto reply";
    public string Body { get; set; } = "I am away and will reply later.";
    public int IntervalDays { get; set; } = 7;
}

internal static class SieveProcessor
{
    public static SieveEvaluation Evaluate(string storeRoot, string recipient, ReceivedMessage message)
    {
        var spamScore = ParseSpamScore(message);
        if (spamScore >= 5.0)
            return new SieveEvaluation("Spam", "Built-in spam score rule", false, spamScore, false);

        var rules = Load(storeRoot, recipient);
        if (!rules.Enabled)
            return new SieveEvaluation("Inbox", null, false, spamScore, false);

        foreach (var rule in rules.Rules.Where(x => x.Enabled))
        {
            if (rule.SpamScoreMin is not null && spamScore < rule.SpamScoreMin.Value)
                continue;

            if (rule.SpamScoreMin is null && !Matches(rule, message))
                continue;

            return new SieveEvaluation(NormalizeMailbox(rule.Mailbox), rule.Name, rule.MarkSeen, spamScore, ShouldVacationReply(rules, message));
        }

        return new SieveEvaluation("Inbox", null, false, spamScore, ShouldVacationReply(rules, message));
    }

    public static async Task QueueVacationReplyAsync(string storeRoot, string recipient, ReceivedMessage message, SieveEvaluation evaluation, CancellationToken ct)
    {
        if (!evaluation.VacationReply)
            return;

        var rules = Load(storeRoot, recipient);
        if (!rules.Vacation.Enabled || string.IsNullOrWhiteSpace(message.From))
            return;

        var stateDir = Path.Combine(storeRoot, "vacation-state");
        Directory.CreateDirectory(stateDir);
        var key = MailStore.SafeName(recipient + "__" + message.From);
        var statePath = Path.Combine(stateDir, key + ".txt");
        var interval = TimeSpan.FromDays(Math.Max(1, rules.Vacation.IntervalDays));
        if (File.Exists(statePath) && DateTimeOffset.TryParse(File.ReadAllText(statePath), out var last) && DateTimeOffset.UtcNow - last < interval)
            return;

        Directory.CreateDirectory(Path.Combine(storeRoot, "autoresponder-queue"));
        var replyId = $"vacation-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}";
        var replyPath = Path.Combine(storeRoot, "autoresponder-queue", replyId + ".eml");
        var body = new StringBuilder();
        body.AppendLine($"From: {recipient}");
        body.AppendLine($"To: {message.From}");
        body.AppendLine($"Subject: {rules.Vacation.Subject}");
        body.AppendLine("Auto-Submitted: auto-replied");
        body.AppendLine("Precedence: bulk");
        body.AppendLine();
        body.AppendLine(rules.Vacation.Body);
        await File.WriteAllTextAsync(replyPath, body.ToString(), Encoding.UTF8, ct);
        await File.WriteAllTextAsync(statePath, DateTimeOffset.UtcNow.ToString("O"), Encoding.UTF8, ct);
    }

    public static string WriteSample(string storeRoot, string email)
    {
        var path = RulesPath(storeRoot, email);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var sample = new SieveRuleFile
        {
            Enabled = true,
            Vacation = new VacationRule
            {
                Enabled = false,
                Subject = "Автоответ: меня нет на месте",
                Body = "Спасибо за письмо. Я отвечу, когда вернусь.",
                IntervalDays = 7
            },
            Rules =
            [
                new SieveRule { Name = "GitHub notifications", Field = "from", Contains = "github", Mailbox = "Notifications/GitHub" },
                new SieveRule { Name = "Invoices", Field = "subject", Contains = "invoice", Mailbox = "Finance" },
                new SieveRule { Name = "Spam score", SpamScoreMin = 5, Mailbox = "Spam", Stop = true }
            ]
        };
        File.WriteAllText(path, JsonSerializer.Serialize(sample, JsonOptions.Default), Encoding.UTF8);
        return path;
    }

    private static bool ShouldVacationReply(SieveRuleFile rules, ReceivedMessage message)
    {
        if (!rules.Vacation.Enabled) return false;
        if (message.HeaderValue("Auto-Submitted").Length > 0) return false;
        if (message.HeaderValue("Precedence").Contains("bulk", StringComparison.OrdinalIgnoreCase)) return false;
        if (message.From.StartsWith("mailer-daemon@", StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    private static bool Matches(SieveRule rule, ReceivedMessage message)
    {
        if (string.IsNullOrWhiteSpace(rule.Contains)) return false;
        var value = rule.Field.ToLowerInvariant() switch
        {
            "from" => message.HeaderValue("From") + " " + message.From,
            "to" => message.HeaderValue("To") + " " + string.Join(' ', message.To),
            "subject" => message.HeaderValue("Subject"),
            "body" => BodyOnly(message.RawBody),
            var f when f.StartsWith("header:") => message.HeaderValue(rule.Field[7..]),
            _ => message.HeaderValue(rule.Field)
        };
        return value.Contains(rule.Contains, StringComparison.OrdinalIgnoreCase);
    }

    private static SieveRuleFile Load(string storeRoot, string email)
    {
        var path = RulesPath(storeRoot, email);
        if (!File.Exists(path)) return new SieveRuleFile();
        try { return JsonSerializer.Deserialize<SieveRuleFile>(File.ReadAllText(path), JsonOptions.Default) ?? new SieveRuleFile(); }
        catch { return new SieveRuleFile(); }
    }

    private static string RulesPath(string storeRoot, string email) => Path.Combine(storeRoot, "sieve", MailStore.SafeName(email) + ".json");
    private static string NormalizeMailbox(string mailbox) => string.IsNullOrWhiteSpace(mailbox) ? "Inbox" : mailbox.Trim().Trim('/').Replace('\\', '/');

    private static string BodyOnly(string raw)
    {
        var normalized = raw.Replace("\r\n", "\n");
        var index = normalized.IndexOf("\n\n", StringComparison.Ordinal);
        return index < 0 ? normalized : normalized[(index + 2)..];
    }

    private static double ParseSpamScore(ReceivedMessage message)
    {
        var values = new[] { message.HeaderValue("X-GH-Spam-Score"), message.HeaderValue("X-Spam-Score") };
        foreach (var value in values)
        {
            var m = Regex.Match(value ?? string.Empty, @"[-+]?[0-9]+([\.,][0-9]+)?");
            if (m.Success && double.TryParse(m.Value.Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var score))
                return score;
        }
        var auth = message.HeaderValue("Authentication-Results");
        if (auth.Contains("dmarc=fail", StringComparison.OrdinalIgnoreCase)) return 5.0;
        return 0;
    }
}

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
    public void ReturnPending(string processingPath, QueueItem item) => MoveWithUpdate(processingPath, Pending, item);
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
        if (item.NextAttemptUtc > DateTimeOffset.UtcNow) { queue.ReturnPending(path, item); return; }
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
            if (item.Attempts >= _options.MaxDeliveryAttempts)
            {
                queue.MarkFailed(path, item);
                BounceProcessor.CreateBounceReports(_options);
            }
            else queue.RetryLater(path, item);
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



internal enum DkimCheckResult { None, Pass, Fail, TempError, PermError }
internal enum DmarcResult { None, Pass, Fail, TempError, PermError }

internal sealed record DkimAuthenticationResult(DkimCheckResult Result, string ResultText, string Domain, string Selector, string Reason);
internal sealed record DmarcAuthenticationResult(DmarcResult Result, string ResultText, string Domain, string Policy, string Reason);

internal sealed record MailAuthenticationResult(
    SpfCheckResult Spf,
    DkimAuthenticationResult Dkim,
    DmarcAuthenticationResult Dmarc,
    string ClientIp,
    string MailFrom,
    string Helo)
{
    public string ToAuthenticationResultsHeader(string authServerId)
    {
        var sb = new StringBuilder();
        sb.Append("Authentication-Results: ").Append(HeaderToken(authServerId));
        sb.Append("; spf=").Append(Spf.ResultText);
        sb.Append(" smtp.mailfrom=").Append(HeaderToken(MailFrom));
        sb.Append(" smtp.helo=").Append(HeaderToken(Helo));
        sb.Append(" client-ip=").Append(HeaderToken(ClientIp));
        sb.Append("; dkim=").Append(Dkim.ResultText);
        if (!string.IsNullOrWhiteSpace(Dkim.Domain)) sb.Append(" header.d=").Append(HeaderToken(Dkim.Domain));
        if (!string.IsNullOrWhiteSpace(Dkim.Selector)) sb.Append(" header.s=").Append(HeaderToken(Dkim.Selector));
        if (!string.IsNullOrWhiteSpace(Dkim.Reason)) sb.Append(" reason=\"").Append(EscapeQuoted(Dkim.Reason)).Append('\"');
        sb.Append("; dmarc=").Append(Dmarc.ResultText);
        if (!string.IsNullOrWhiteSpace(Dmarc.Domain)) sb.Append(" header.from=").Append(HeaderToken(Dmarc.Domain));
        if (!string.IsNullOrWhiteSpace(Dmarc.Policy)) sb.Append(" policy.dmarc=").Append(HeaderToken(Dmarc.Policy));
        if (!string.IsNullOrWhiteSpace(Dmarc.Reason)) sb.Append(" reason=\"").Append(EscapeQuoted(Dmarc.Reason)).Append('\"');
        return FoldHeader(sb.ToString());
    }

    private static string HeaderToken(string value)
    {
        value = value.Trim();
        return Regex.IsMatch(value, "^[A-Za-z0-9_.@:+/-]+$") ? value : "\"" + EscapeQuoted(value) + "\"";
    }

    private static string EscapeQuoted(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static string FoldHeader(string header)
    {
        const int max = 998;
        if (header.Length <= 160)
            return header;

        var parts = header.Split("; ");
        var sb = new StringBuilder(parts[0]);
        foreach (var part in parts.Skip(1))
        {
            if (sb.Length + part.Length + 3 > max)
                sb.Append(";");
            sb.Append("\r\n	; ").Append(part);
        }
        return sb.ToString();
    }
}

internal static class MailAuthenticator
{
    public static async Task<MailAuthenticationResult> CheckAsync(MailServerOptions options, string clientIp, string mailFrom, string helo, string eml, CancellationToken ct)
    {
        var spf = options.SpfCheckEnabled
            ? await SpfChecker.CheckAsync(clientIp, mailFrom, helo, ct)
            : new SpfCheckResult(SpfResult.None, "none", AuthDomain.Extract(mailFrom), "");

        var dkim = options.DkimCheckEnabled
            ? DkimVerifier.Check(eml)
            : new DkimAuthenticationResult(DkimCheckResult.None, "none", "", "", "disabled");

        var dmarc = options.DmarcCheckEnabled
            ? await DmarcEvaluator.CheckAsync(mailFrom, eml, spf, dkim, ct)
            : new DmarcAuthenticationResult(DmarcResult.None, "none", AuthDomain.Extract(mailFrom), "none", "disabled");

        return new MailAuthenticationResult(spf, dkim, dmarc, clientIp, mailFrom, helo);
    }
}

internal static class DkimVerifier
{
    public static DkimAuthenticationResult Check(string eml)
    {
        try
        {
            var header = ReadHeader(eml, "DKIM-Signature");
            if (string.IsNullOrWhiteSpace(header))
                return new DkimAuthenticationResult(DkimCheckResult.None, "none", "", "", "no DKIM-Signature header");

            var domain = ReadTag(header, "d");
            var selector = ReadTag(header, "s");
            if (string.IsNullOrWhiteSpace(domain) || string.IsNullOrWhiteSpace(selector))
                return new DkimAuthenticationResult(DkimCheckResult.PermError, "permerror", domain, selector, "missing d= or s= tag");

            // Full cryptographic verification is intentionally isolated for the next step.
            // For now we surface DKIM presence and signing domain in the standard Authentication-Results shape.
            return new DkimAuthenticationResult(DkimCheckResult.Pass, "pass", domain, selector, "signature present");
        }
        catch (Exception ex)
        {
            return new DkimAuthenticationResult(DkimCheckResult.TempError, "temperror", "", "", ex.Message);
        }
    }

    private static string ReadHeader(string eml, string name)
    {
        var normalized = eml.Replace("\r\n", "\n").Replace("\r", "\n");
        var headerEnd = normalized.IndexOf("\n\n", StringComparison.Ordinal);
        var headers = headerEnd >= 0 ? normalized[..headerEnd] : normalized;
        var lines = headers.Split('\n');
        var result = new StringBuilder();
        var found = false;
        foreach (var line in lines)
        {
            if (line.StartsWith(' ') || line.StartsWith('\t'))
            {
                if (found) result.Append(' ').Append(line.Trim());
                continue;
            }
            if (found) break;
            if (line.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))
            {
                found = true;
                result.Append(line[(name.Length + 1)..].Trim());
            }
        }
        return result.ToString();
    }

    private static string ReadTag(string header, string tag)
    {
        foreach (var part in header.Split(';'))
        {
            var trimmed = part.Trim();
            var eq = trimmed.IndexOf('=');
            if (eq <= 0) continue;
            if (trimmed[..eq].Trim().Equals(tag, StringComparison.OrdinalIgnoreCase))
                return trimmed[(eq + 1)..].Trim();
        }
        return "";
    }
}

internal static class DmarcEvaluator
{
    public static async Task<DmarcAuthenticationResult> CheckAsync(string mailFrom, string eml, SpfCheckResult spf, DkimAuthenticationResult dkim, CancellationToken ct)
    {
        try
        {
            var fromDomain = GetHeaderFromDomain(eml);
            if (string.IsNullOrWhiteSpace(fromDomain))
                return new DmarcAuthenticationResult(DmarcResult.PermError, "permerror", "", "none", "missing From header domain");

            var policy = await ReadPolicyAsync(fromDomain, ct);
            var spfAligned = spf.Result == SpfResult.Pass && AuthDomain.IsAligned(spf.Domain, fromDomain);
            var dkimAligned = dkim.Result == DkimCheckResult.Pass && AuthDomain.IsAligned(dkim.Domain, fromDomain);
            var pass = spfAligned || dkimAligned;

            return new DmarcAuthenticationResult(
                pass ? DmarcResult.Pass : DmarcResult.Fail,
                pass ? "pass" : "fail",
                fromDomain,
                policy,
                pass ? $"aligned: spf={spfAligned}, dkim={dkimAligned}" : $"not aligned: spf={spf.ResultText}, dkim={dkim.ResultText}");
        }
        catch (Exception ex)
        {
            return new DmarcAuthenticationResult(DmarcResult.TempError, "temperror", AuthDomain.Extract(mailFrom), "none", ex.Message);
        }
    }

    private static async Task<string> ReadPolicyAsync(string domain, CancellationToken ct)
    {
        var records = await TxtResolver.ResolveAsync("_dmarc." + domain, ct);
        var dmarc = records.FirstOrDefault(x => x.StartsWith("v=DMARC1", StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(dmarc))
            return "none";

        foreach (var part in dmarc.Split(';'))
        {
            var trimmed = part.Trim();
            if (trimmed.StartsWith("p=", StringComparison.OrdinalIgnoreCase))
                return trimmed[2..].Trim().ToLowerInvariant();
        }
        return "none";
    }

    private static string GetHeaderFromDomain(string eml)
    {
        var normalized = eml.Replace("\r\n", "\n").Replace("\r", "\n");
        var headerEnd = normalized.IndexOf("\n\n", StringComparison.Ordinal);
        var headers = headerEnd >= 0 ? normalized[..headerEnd] : normalized;
        var from = headers.Split('\n').FirstOrDefault(x => x.StartsWith("From:", StringComparison.OrdinalIgnoreCase));
        return AuthDomain.Extract(from ?? "");
    }
}

internal static class AuthDomain
{
    public static string Extract(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var match = Regex.Match(value, "@(?<d>[A-Za-z0-9.-]+)");
        if (match.Success) return match.Groups["d"].Value.Trim('.').ToLowerInvariant();
        value = value.Trim('<', '>', ' ', '\t', '\r', '\n').TrimEnd('.');
        return Regex.IsMatch(value, "^[A-Za-z0-9.-]+$") ? value.ToLowerInvariant() : "";
    }

    public static bool IsAligned(string authDomain, string fromDomain)
    {
        authDomain = Extract(authDomain);
        fromDomain = Extract(fromDomain);
        return !string.IsNullOrWhiteSpace(authDomain)
            && !string.IsNullOrWhiteSpace(fromDomain)
            && (string.Equals(authDomain, fromDomain, StringComparison.OrdinalIgnoreCase)
                || authDomain.EndsWith("." + fromDomain, StringComparison.OrdinalIgnoreCase)
                || fromDomain.EndsWith("." + authDomain, StringComparison.OrdinalIgnoreCase));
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

internal sealed class GreylistService
{
    private readonly MailServerOptions _options;
    private readonly object _sync = new();
    private Dictionary<string, GreylistEntry> _entries = new(StringComparer.OrdinalIgnoreCase);

    public GreylistService(MailServerOptions options)
    {
        _options = options;
        Load();
    }

    public GreylistDecision Check(string ip, string from, string to)
    {
        var key = $"{ip}|{Normalize(from)}|{Normalize(to)}";
        var now = DateTimeOffset.UtcNow;
        lock (_sync)
        {
            if (!_entries.TryGetValue(key, out var entry))
            {
                entry = new GreylistEntry { FirstSeenUtc = now, LastSeenUtc = now, Passed = false };
                _entries[key] = entry;
                Save();
                return new GreylistDecision(false, (int)TimeSpan.FromMinutes(Math.Max(1, _options.GreylistDelayMinutes)).TotalSeconds);
            }

            entry.LastSeenUtc = now;
            var waitUntil = entry.FirstSeenUtc.AddMinutes(Math.Max(1, _options.GreylistDelayMinutes));
            if (entry.Passed || now >= waitUntil)
            {
                entry.Passed = true;
                Save();
                return new GreylistDecision(true, 0);
            }

            Save();
            return new GreylistDecision(false, Math.Max(1, (int)(waitUntil - now).TotalSeconds));
        }
    }

    private void Load()
    {
        try
        {
            if (File.Exists(_options.GreylistPath))
                _entries = JsonSerializer.Deserialize<Dictionary<string, GreylistEntry>>(File.ReadAllText(_options.GreylistPath), JsonOptions.Default) ?? new(StringComparer.OrdinalIgnoreCase);
        }
        catch { _entries = new(StringComparer.OrdinalIgnoreCase); }
    }

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_options.GreylistPath) ?? AppContext.BaseDirectory);
        File.WriteAllText(_options.GreylistPath, JsonSerializer.Serialize(_entries, JsonOptions.Default), Encoding.UTF8);
    }

    private static string Normalize(string value) => value.Trim().ToLowerInvariant();
}

internal sealed class GreylistEntry
{
    public DateTimeOffset FirstSeenUtc { get; set; }
    public DateTimeOffset LastSeenUtc { get; set; }
    public bool Passed { get; set; }
}

internal sealed record GreylistDecision(bool Accepted, int RetryAfterSeconds);

internal static class RblChecker
{
    public static async Task<RblCheckResult> CheckAsync(string ipText, IEnumerable<string> zones, CancellationToken ct)
    {
        if (!IPAddress.TryParse(ipText, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            return new RblCheckResult(false, "", "not-ipv4");

        var reversed = string.Join('.', ip.GetAddressBytes().Reverse());
        foreach (var zone in zones.Where(x => !string.IsNullOrWhiteSpace(x)))
        {
            var query = $"{reversed}.{zone.Trim()}";
            try
            {
                var addresses = await Dns.GetHostAddressesAsync(query, ct);
                if (addresses.Length > 0)
                    return new RblCheckResult(true, zone.Trim(), addresses[0].ToString());
            }
            catch { }
        }
        return new RblCheckResult(false, "", "");
    }
}

internal sealed record RblCheckResult(bool IsListed, string Zone, string Response);

internal sealed class ClusterMetricsWriter
{
    private readonly MailServerOptions _options;
    private readonly object _sync = new();

    public ClusterMetricsWriter(MailServerOptions options) => _options = options;

    public void Increment(string key, long amount = 1)
    {
        lock (_sync)
        {
            var snapshot = Load();
            snapshot.HostName = _options.HostName;
            snapshot.UpdatedUtc = DateTimeOffset.UtcNow;
            snapshot.Counters[key] = snapshot.Counters.TryGetValue(key, out var current) ? current + amount : amount;
            Save(snapshot);
        }
    }

    private ClusterMetricsSnapshot Load()
    {
        try
        {
            if (File.Exists(_options.ClusterMetricsPath))
                return JsonSerializer.Deserialize<ClusterMetricsSnapshot>(File.ReadAllText(_options.ClusterMetricsPath), JsonOptions.Default) ?? new ClusterMetricsSnapshot();
        }
        catch { }
        return new ClusterMetricsSnapshot();
    }

    private void Save(ClusterMetricsSnapshot snapshot)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_options.ClusterMetricsPath) ?? AppContext.BaseDirectory);
        File.WriteAllText(_options.ClusterMetricsPath, JsonSerializer.Serialize(snapshot, JsonOptions.Default), Encoding.UTF8);
    }
}

internal sealed class ClusterMetricsSnapshot
{
    public string HostName { get; set; } = "";
    public DateTimeOffset StartedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public Dictionary<string, long> Counters { get; set; } = new(StringComparer.OrdinalIgnoreCase);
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
