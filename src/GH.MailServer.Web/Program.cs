using GH.MailServer.Web.Components;
using GH.MailServer.Web.Services;
using GH.MailServer.Web.Hubs;
using GH.MailServer.Web.Services.Cluster;
using GH.MailServer.Web.Services.Security;
using GH.MailServer.Web.Services.Search;
using GH.MailServer.Web.Services.Sieve;
using Microsoft.AspNetCore.StaticFiles;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.Configure<WebMailOptions>(builder.Configuration.GetSection("WebMail"));
builder.Services.AddSingleton<DomainService>();
builder.Services.AddSingleton<SessionStore>();
builder.Services.AddSingleton<MailStoreWebService>();
builder.Services.AddSingleton<QueueDashboardService>();
builder.Services.AddSingleton<OutboundQueueService>();
builder.Services.AddHostedService<OutboundQueueWorker>();
builder.Services.AddSingleton<CampaignDashboardService>();
builder.Services.AddSingleton<ContactBookService>();
builder.Services.AddSingleton<RulesEngineService>();
builder.Services.AddSingleton<CalendarService>();
builder.Services.AddSingleton<ApiKeyService>();
builder.Services.AddSingleton<WebhookService>();
builder.Services.AddSingleton<SenderReputationService>();
builder.Services.AddSingleton<BayesianSpamClassifierService>();
builder.Services.AddSingleton<ClusterNodeService>();
builder.Services.AddSingleton<ClusterMetricsService>();
builder.Services.AddSingleton<ClusterRealtimeService>();
builder.Services.AddSingleton<ImapComplianceService>();
builder.Services.AddSingleton<MailIndex>();
builder.Services.AddSingleton<SearchService>();
builder.Services.AddSingleton<JwtTokenService>();
builder.Services.AddSingleton<RefreshTokenService>();
builder.Services.AddSingleton<ImapAuthService>();
builder.Services.AddSingleton<MailAnalyticsService>();
builder.Services.AddSingleton<SieveRuleService>();
builder.Services.AddHttpClient("webhooks");
builder.Services.AddSignalR();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
    app.UseHttpsRedirection();
}
app.UseStaticFiles();
app.UseAntiforgery();

app.MapGet("/attachment/{mailbox}/{file}/{attachment}", (string mailbox, string file, string attachment, SessionStore session, MailStoreWebService mail) =>
{
    if (!session.IsLoggedIn) return Results.Unauthorized();
    var stream = mail.OpenAttachment(session.CurrentEmail, Uri.UnescapeDataString(mailbox), Uri.UnescapeDataString(file), Uri.UnescapeDataString(attachment));
    if (stream is null) return Results.NotFound();

    var provider = new FileExtensionContentTypeProvider();
    if (!provider.TryGetContentType(attachment, out var contentType)) contentType = "application/octet-stream";
    return Results.File(stream, contentType, attachment);
});


app.MapGet("/calendar/ics/{id}", (string id, SessionStore session, CalendarService calendar) =>
{
    if (!session.IsLoggedIn) return Results.Unauthorized();
    var ev = calendar.Get(session.CurrentEmail, id);
    if (ev is null) return Results.NotFound();
    var ics = CalendarService.BuildIcs(session.CurrentEmail, ev);
    return Results.Text(ics, "text/calendar; charset=utf-8");
});


var api = app.MapGroup("/api");

api.MapGet("/health", () => Results.Ok(new { ok = true, name = "GH.MailServer", utc = DateTimeOffset.UtcNow }));

api.MapGet("/stats", (HttpContext http, ApiKeyService keys, QueueDashboardService queue) =>
{
    var auth = keys.Require(http, "stats.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(new { queue = queue.Counters(), utc = DateTimeOffset.UtcNow });
});

api.MapGet("/cluster/metrics", (HttpContext http, ApiKeyService keys, ClusterMetricsService metrics) =>
{
    var auth = keys.Require(http, "stats.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(metrics.GetSnapshot());
});

api.MapPost("/send", async (HttpContext http, ApiKeyService keys, OutboundQueueService queue, WebhookService hooks, ApiSendRequest request, CancellationToken ct) =>
{
    var auth = keys.Require(http, "mail.send");
    if (!auth.Success) return AuthError(auth);
    if (string.IsNullOrWhiteSpace(request.From) || string.IsNullOrWhiteSpace(request.To)) return Results.BadRequest(new { error = "From and To are required." });

    var attachments = request.Attachments.Select(x => new ComposeAttachment(
        x.FileName,
        string.IsNullOrWhiteSpace(x.ContentType) ? "application/octet-stream" : x.ContentType,
        Convert.FromBase64String(x.Base64))).ToList();

    var path = await queue.EnqueueAsync(request.From, request.To, request.Subject ?? "", request.Body ?? "", request.IsHtml, attachments, ct);
    var response = new ApiSendResponse(Path.GetFileName(path), request.From, request.To, request.Subject ?? "", DateTimeOffset.UtcNow);
    hooks.Publish("queue.enqueued", response);
    return Results.Ok(response);
});

api.MapGet("/messages", (HttpContext http, ApiKeyService keys, MailStoreWebService mail, string email, string? mailbox, string? search) =>
{
    var auth = keys.Require(http, "mail.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(mail.List(email, string.IsNullOrWhiteSpace(mailbox) ? "Inbox" : mailbox, search));
});

api.MapGet("/message/{mailbox}/{file}", (HttpContext http, ApiKeyService keys, MailStoreWebService mail, string email, string mailbox, string file) =>
{
    var auth = keys.Require(http, "mail.read");
    if (!auth.Success) return AuthError(auth);
    var msg = mail.Read(email, mailbox, file);
    return msg is null ? Results.NotFound() : Results.Ok(msg);
});

api.MapDelete("/message/{mailbox}/{file}", (HttpContext http, ApiKeyService keys, MailStoreWebService mail, WebhookService hooks, string email, string mailbox, string file) =>
{
    var auth = keys.Require(http, "mail.write");
    if (!auth.Success) return AuthError(auth);
    mail.Delete(email, mailbox, file);
    hooks.Publish("message.deleted", new { email, mailbox, file });
    return Results.Ok(new { ok = true });
});

api.MapPost("/message/{mailbox}/{file}/read", (HttpContext http, ApiKeyService keys, MailStoreWebService mail, WebhookService hooks, string email, string mailbox, string file, ApiMessageReadRequest request) =>
{
    var auth = keys.Require(http, "mail.write");
    if (!auth.Success) return AuthError(auth);
    mail.MarkAsRead(email, mailbox, file, request.IsRead);
    hooks.Publish("message.read.changed", new { email, mailbox, file, request.IsRead });
    return Results.Ok(new { ok = true });
});

api.MapPost("/message/{mailbox}/{file}/star", (HttpContext http, ApiKeyService keys, MailStoreWebService mail, WebhookService hooks, string email, string mailbox, string file, ApiMessageStarRequest request) =>
{
    var auth = keys.Require(http, "mail.write");
    if (!auth.Success) return AuthError(auth);
    mail.SetStarred(email, mailbox, file, request.IsStarred);
    hooks.Publish("message.star.changed", new { email, mailbox, file, request.IsStarred });
    return Results.Ok(new { ok = true });
});

api.MapPost("/message/{mailbox}/{file}/move", (HttpContext http, ApiKeyService keys, MailStoreWebService mail, WebhookService hooks, string email, string mailbox, string file, ApiMessageMoveRequest request) =>
{
    var auth = keys.Require(http, "mail.write");
    if (!auth.Success) return AuthError(auth);
    if (string.IsNullOrWhiteSpace(request.TargetMailbox)) return Results.BadRequest(new { error = "TargetMailbox is required." });
    mail.Move(email, mailbox, file, request.TargetMailbox);
    hooks.Publish("message.moved", new { email, sourceMailbox = mailbox, targetMailbox = request.TargetMailbox, file });
    return Results.Ok(new { ok = true });
});

api.MapPost("/messages/incoming", async (HttpContext http, ApiKeyService keys, MailStoreWebService mail, WebhookService hooks, ApiIncomingMessageRequest request, CancellationToken ct) =>
{
    var auth = keys.Require(http, "mail.write");
    if (!auth.Success) return AuthError(auth);
    if (string.IsNullOrWhiteSpace(request.To) || string.IsNullOrWhiteSpace(request.RawEml)) return Results.BadRequest(new { error = "To and RawEml are required." });
    var path = await mail.StoreIncomingAsync(request.To, request.RawEml, ct);
    hooks.Publish("message.incoming.saved", new { request.To, file = Path.GetFileName(path) });
    return Results.Ok(new { ok = true, file = Path.GetFileName(path) });
});

api.MapGet("/queue", (HttpContext http, ApiKeyService keys, QueueDashboardService queue, string? folder) =>
{
    var auth = keys.Require(http, "queue.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(new { counters = queue.Counters(), items = queue.List(string.IsNullOrWhiteSpace(folder) ? "pending" : folder) });
});

api.MapGet("/contacts", (HttpContext http, ApiKeyService keys, ContactBookService contacts, string email, string? search) =>
{
    var auth = keys.Require(http, "contacts.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(contacts.List(email, search));
});

api.MapPost("/contacts", (HttpContext http, ApiKeyService keys, ContactBookService contacts, WebhookService hooks, string email, ContactEditModel model) =>
{
    var auth = keys.Require(http, "contacts.write");
    if (!auth.Success) return AuthError(auth);
    contacts.Save(email, model);
    hooks.Publish("contact.saved", new { email, model.Email, model.Name });
    return Results.Ok(new { ok = true });
});

api.MapGet("/calendar", (HttpContext http, ApiKeyService keys, CalendarService calendar, string email) =>
{
    var auth = keys.Require(http, "calendar.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(calendar.List(email));
});

api.MapPost("/calendar", (HttpContext http, ApiKeyService keys, CalendarService calendar, WebhookService hooks, string email, CalendarEventEdit model) =>
{
    var auth = keys.Require(http, "calendar.write");
    if (!auth.Success) return AuthError(auth);
    var ev = calendar.Save(email, model);
    hooks.Publish("calendar.event.saved", new { email, ev.Id, ev.Title, ev.StartLocal, ev.EndLocal });
    return Results.Ok(ev);
});

api.MapPost("/calendar/{id}/invite", (HttpContext http, ApiKeyService keys, CalendarService calendar, WebhookService hooks, string email, string id) =>
{
    var auth = keys.Require(http, "calendar.write");
    if (!auth.Success) return AuthError(auth);
    var ev = calendar.Get(email, id);
    if (ev is null) return Results.NotFound();
    var result = calendar.SendInvite(email, ev);
    hooks.Publish("calendar.invite.sent", new { email, ev.Id, ev.Title, ev.Attendees });
    return Results.Ok(new { ok = true, result });
});

api.MapGet("/webhooks", (HttpContext http, ApiKeyService keys, WebhookService hooks) =>
{
    var auth = keys.Require(http, "webhooks.write");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(hooks.List());
});

api.MapPost("/webhooks", (HttpContext http, ApiKeyService keys, WebhookService hooks, ApiWebhookRequest request) =>
{
    var auth = keys.Require(http, "webhooks.write");
    if (!auth.Success) return AuthError(auth);
    if (string.IsNullOrWhiteSpace(request.Url)) return Results.BadRequest(new { error = "Url is required." });
    var row = hooks.Add(request.Url, string.IsNullOrWhiteSpace(request.Events) ? "*" : request.Events, request.Secret);
    return Results.Ok(row);
});

api.MapDelete("/webhooks/{id}", (HttpContext http, ApiKeyService keys, WebhookService hooks, string id) =>
{
    var auth = keys.Require(http, "webhooks.write");
    if (!auth.Success) return AuthError(auth);
    hooks.Delete(id);
    return Results.Ok(new { ok = true });
});


api.MapGet("/domains", (HttpContext http, ApiKeyService keys, DomainService domains) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(domains.ListDomains());
});

api.MapPost("/domains", (HttpContext http, ApiKeyService keys, DomainService domains, DomainEditModel model) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(domains.SaveDomain(model));
});

api.MapDelete("/domains/{domain}", (HttpContext http, ApiKeyService keys, DomainService domains, string domain) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    domains.DeleteDomain(domain);
    return Results.Ok(new { ok = true });
});

api.MapGet("/users", (HttpContext http, ApiKeyService keys, DomainService domains, string? domain) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(domains.ListUsers(domain));
});

api.MapPost("/users", (HttpContext http, ApiKeyService keys, DomainService domains, UserEditModel model) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(domains.SaveUser(model));
});

api.MapDelete("/users/{email}", (HttpContext http, ApiKeyService keys, DomainService domains, string email) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    domains.DeleteUser(email);
    return Results.Ok(new { ok = true });
});

api.MapGet("/aliases", (HttpContext http, ApiKeyService keys, DomainService domains, string? domain) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(domains.ListAliases(domain));
});

api.MapPost("/aliases", (HttpContext http, ApiKeyService keys, DomainService domains, AliasEditModel model) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(domains.SaveAlias(model));
});

api.MapDelete("/aliases/{source}", (HttpContext http, ApiKeyService keys, DomainService domains, string source) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    domains.DeleteAlias(source);
    return Results.Ok(new { ok = true });
});

api.MapGet("/api-keys", (HttpContext http, ApiKeyService keys) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(keys.ListKeys().Select(x => x with { Key = MaskKey(x.Key) }));
});

api.MapPost("/api-keys", (HttpContext http, ApiKeyService keys, ApiCreateKeyRequest request) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    var row = keys.Create(request.Name ?? "API Key", request.Scopes ?? "mail.send", request.RateLimitPerMinute <= 0 ? 120 : request.RateLimitPerMinute);
    return Results.Ok(row);
});

static IResult AuthError(ApiAuthResult auth) => Results.Json(new { error = auth.Error }, statusCode: auth.StatusCode);
static string MaskKey(string key) => key.Length <= 8 ? "********" : key[..4] + "..." + key[^4..];

app.MapHub<ClusterHub>("/clusterHub");

app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

app.Run();


public sealed class ApiSendRequest
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public string? Subject { get; set; }
    public string? Body { get; set; }
    public bool IsHtml { get; set; }
    public List<ApiAttachmentRequest> Attachments { get; set; } = [];
}

public sealed class ApiAttachmentRequest
{
    public string FileName { get; set; } = "attachment.bin";
    public string ContentType { get; set; } = "application/octet-stream";
    public string Base64 { get; set; } = "";
}

public sealed record ApiSendResponse(string FileName, string From, string To, string Subject, DateTimeOffset CreatedUtc);

public sealed class ApiMessageReadRequest
{
    public bool IsRead { get; set; } = true;
}

public sealed class ApiMessageStarRequest
{
    public bool IsStarred { get; set; }
}

public sealed class ApiMessageMoveRequest
{
    public string TargetMailbox { get; set; } = "Inbox";
}

public sealed class ApiIncomingMessageRequest
{
    public string To { get; set; } = "";
    public string RawEml { get; set; } = "";
}

public sealed class ApiWebhookRequest
{
    public string Url { get; set; } = "";
    public string Events { get; set; } = "*";
    public string? Secret { get; set; }
}

public sealed class ApiCreateKeyRequest
{
    public string? Name { get; set; }
    public string? Scopes { get; set; }
    public int RateLimitPerMinute { get; set; }
}
