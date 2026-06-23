using DevExpress.Blazor;
using GH.MailServer.Web.Components;
using GH.MailServer.Web.Services;
using GH.MailServer.Web.Hubs;
using GH.MailServer.Web.Services.Cluster;
using GH.MailServer.Web.Services.Security;
using GH.MailServer.Web.Services.Compliance;
using GH.MailServer.Web.Services.Search;
using GH.MailServer.Web.Services.Sieve;
using GH.MailServer.Web.Services.PublicApi;
using GH.MailServer.Web.Services.Deliverability;
using GH.MailServer.Web.Services.Storage;
using GH.MailServer.Web.Services.Cloud;
using GH.MailServer.Web.Services.Telemetry;
using GH.MailServer.Web.Services.MailNet;
using GH.MailServer.Web.Services.Infrastructure;
using GH.MailServer.Web.Services.Creation;
using GH.MailServer.Web.Services.Agents;
using Microsoft.AspNetCore.StaticFiles;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddDevExpressBlazor();
builder.Services.Configure<WebMailOptions>(builder.Configuration.GetSection("WebMail"));
builder.Services.AddSingleton<DomainService>();
builder.Services.AddSingleton<TenantService>();
builder.Services.AddSingleton<SessionStore>();
builder.Services.AddSingleton<MailStoreWebService>();
builder.Services.AddSingleton<QueueDashboardService>();
builder.Services.AddSingleton<OutboundQueueService>();
builder.Services.AddSingleton<BulkMailService>();
builder.Services.AddHostedService<OutboundQueueWorker>();
builder.Services.AddSingleton<CampaignDashboardService>();
builder.Services.AddSingleton<ContactBookService>();
builder.Services.AddSingleton<ContactImportService>();
builder.Services.AddSingleton<RulesEngineService>();
builder.Services.AddSingleton<CalendarService>();
builder.Services.AddSingleton<ApiKeyService>();
builder.Services.AddSingleton<WebhookService>();
builder.Services.AddSingleton<PublicApiService>();
builder.Services.AddSingleton<EventBusService>();
builder.Services.AddSingleton<SenderReputationService>();
builder.Services.AddSingleton<BayesianSpamClassifierService>();
builder.Services.AddSingleton<ClusterNodeService>();
builder.Services.AddSingleton<ClusterMetricsService>();
builder.Services.AddSingleton<ClusterRealtimeService>();
builder.Services.AddSingleton<HighAvailabilityService>();
builder.Services.AddSingleton<ObjectStorageService>();
builder.Services.AddSingleton<CloudControlPlaneService>();
builder.Services.AddSingleton<BeyondInternetService>();
builder.Services.AddSingleton<CreationBranchService>();
builder.Services.AddSingleton<ReturnToEarthService>();
builder.Services.AddSingleton<AgentBranchService>();
builder.Services.AddSingleton<MailNetBranchService>();
builder.Services.AddSingleton<TrinityBranchService>();
builder.Services.AddSingleton<TelemetryService>();
builder.Services.AddSingleton<ImapComplianceService>();
builder.Services.AddSingleton<MailIndex>();
builder.Services.AddSingleton<SearchService>();
builder.Services.AddSingleton<JwtTokenService>();
builder.Services.AddSingleton<RefreshTokenService>();
builder.Services.AddSingleton<ImapAuthService>();
builder.Services.AddSingleton<MailAnalyticsService>();
builder.Services.AddSingleton<DeliverabilityService>();
builder.Services.AddSingleton<DeliverabilityEngineService>();
builder.Services.AddSingleton<TrackingService>();
builder.Services.AddSingleton<SieveRuleService>();
builder.Services.AddSingleton<SecurityComplianceService>();
builder.Services.AddSingleton<ComplianceLayerService>();
builder.Services.AddSingleton<MailIntelligenceService>();
builder.Services.AddSingleton<DlpEngineService>();
builder.Services.AddSingleton<ArchiveVaultService>();
builder.Services.AddSingleton<SecurityCenterService>();
builder.Services.AddSingleton<AbusePreventionService>();
builder.Services.AddHttpClient("webhooks");
builder.Services.AddSignalR();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
    app.UseHttpsRedirection();
}
app.UseStaticFiles();
app.UseAntiforgery();
app.UseSwagger();
app.UseSwaggerUI(options =>
{
    options.SwaggerEndpoint("/swagger/v1/swagger.json", "GH.MailServer Public API v1");
    options.RoutePrefix = "api-docs";
});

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



app.MapGet("/track/open/{messageId}.png", (string messageId, HttpContext http, TrackingService tracking) =>
{
    tracking.RecordOpen(messageId, http);
    var pixel = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMB/ax7Wn0AAAAASUVORK5CYII=");
    http.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
    return Results.File(pixel, "image/png");
});

app.MapGet("/track/click/{trackingId}", (string trackingId, HttpContext http, TrackingService tracking) =>
{
    var result = tracking.RecordClick(trackingId, http);
    return result is null ? Results.NotFound() : Results.Redirect(result.OriginalUrl);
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


api.MapPost("/send/bulk-xlsx", async (HttpContext http, ApiKeyService keys, BulkMailService bulk, ApiBulkSendRequest request, CancellationToken ct) =>
{
    var auth = keys.Require(http, "mail.send");
    if (!auth.Success) return AuthError(auth);

    try
    {
        var result = await bulk.EnqueueBulkAsync(request, ct);
        return Results.Ok(result);
    }
    catch (FormatException ex)
    {
        return Results.BadRequest(new { error = "Invalid base64 payload.", detail = ex.Message });
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

api.MapPost("/send", async (HttpContext http, ApiKeyService keys, OutboundQueueService queue, EventBusService events, ApiSendRequest request, CancellationToken ct) =>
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
    events.Publish("queue.enqueued", response, response.FileName, "queue");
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

api.MapDelete("/message/{mailbox}/{file}", (HttpContext http, ApiKeyService keys, MailStoreWebService mail, EventBusService events, string email, string mailbox, string file) =>
{
    var auth = keys.Require(http, "mail.write");
    if (!auth.Success) return AuthError(auth);
    mail.Delete(email, mailbox, file);
    events.Publish("message.deleted", new { email, mailbox, file }, file, mailbox);
    return Results.Ok(new { ok = true });
});

api.MapPost("/message/{mailbox}/{file}/read", (HttpContext http, ApiKeyService keys, MailStoreWebService mail, EventBusService events, string email, string mailbox, string file, ApiMessageReadRequest request) =>
{
    var auth = keys.Require(http, "mail.write");
    if (!auth.Success) return AuthError(auth);
    mail.MarkAsRead(email, mailbox, file, request.IsRead);
    events.Publish("message.read.changed", new { email, mailbox, file, request.IsRead }, file, mailbox);
    return Results.Ok(new { ok = true });
});

api.MapPost("/message/{mailbox}/{file}/star", (HttpContext http, ApiKeyService keys, MailStoreWebService mail, EventBusService events, string email, string mailbox, string file, ApiMessageStarRequest request) =>
{
    var auth = keys.Require(http, "mail.write");
    if (!auth.Success) return AuthError(auth);
    mail.SetStarred(email, mailbox, file, request.IsStarred);
    events.Publish("message.star.changed", new { email, mailbox, file, request.IsStarred }, file, mailbox);
    return Results.Ok(new { ok = true });
});

api.MapPost("/message/{mailbox}/{file}/move", (HttpContext http, ApiKeyService keys, MailStoreWebService mail, EventBusService events, string email, string mailbox, string file, ApiMessageMoveRequest request) =>
{
    var auth = keys.Require(http, "mail.write");
    if (!auth.Success) return AuthError(auth);
    if (string.IsNullOrWhiteSpace(request.TargetMailbox)) return Results.BadRequest(new { error = "TargetMailbox is required." });
    mail.Move(email, mailbox, file, request.TargetMailbox);
    events.Publish("message.moved", new { email, sourceMailbox = mailbox, targetMailbox = request.TargetMailbox, file }, file, request.TargetMailbox);
    return Results.Ok(new { ok = true });
});

api.MapPost("/messages/incoming", async (HttpContext http, ApiKeyService keys, MailStoreWebService mail, EventBusService events, ApiIncomingMessageRequest request, CancellationToken ct) =>
{
    var auth = keys.Require(http, "mail.write");
    if (!auth.Success) return AuthError(auth);
    if (string.IsNullOrWhiteSpace(request.To) || string.IsNullOrWhiteSpace(request.RawEml)) return Results.BadRequest(new { error = "To and RawEml are required." });
    var path = await mail.StoreIncomingAsync(request.To, request.RawEml, ct);
    events.Publish("message.incoming.saved", new { request.To, file = Path.GetFileName(path) }, Path.GetFileName(path), "Inbox");
    return Results.Ok(new { ok = true, file = Path.GetFileName(path) });
});

api.MapGet("/queue", (HttpContext http, ApiKeyService keys, QueueDashboardService queue, string? folder) =>
{
    var auth = keys.Require(http, "queue.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(new { counters = queue.Counters(), items = queue.List(string.IsNullOrWhiteSpace(folder) ? "pending" : folder) });
});

api.MapPost("/queue/{folder}/{file}/replay", (HttpContext http, ApiKeyService keys, OutboundQueueService queue, EventBusService events, string folder, string file) =>
{
    var auth = keys.Require(http, "queue.write");
    if (!auth.Success) return AuthError(auth);
    var ok = queue.Replay(folder, file);
    if (!ok) return Results.NotFound(new { error = "Queue item not found." });
    events.Publish("queue.replayed", new { folder, file }, file, "queue");
    return Results.Ok(new { ok = true, folder = "pending", file });
});

api.MapGet("/contacts", (HttpContext http, ApiKeyService keys, ContactBookService contacts, string email, string? search) =>
{
    var auth = keys.Require(http, "contacts.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(contacts.List(email, search));
});

api.MapPost("/contacts", (HttpContext http, ApiKeyService keys, ContactBookService contacts, EventBusService events, string email, ContactEditModel model) =>
{
    var auth = keys.Require(http, "contacts.write");
    if (!auth.Success) return AuthError(auth);
    contacts.Save(email, model);
    events.Publish("contact.saved", new { email, model.Email, model.Name }, model.Email, "contacts");
    return Results.Ok(new { ok = true });
});

api.MapPost("/deliverability/check", (HttpContext http, ApiKeyService keys, DeliverabilityService deliverability, ApiDeliverabilityRequest request) =>
{
    var auth = keys.Require(http, "stats.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(deliverability.Inspect(request.From, request.Subject ?? "", request.Body ?? "", request.RawHeaders ?? ""));
});

api.MapGet("/deliverability/dns", (HttpContext http, ApiKeyService keys, DeliverabilityService deliverability, string domain, string? selector) =>
{
    var auth = keys.Require(http, "stats.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(deliverability.BuildDnsHints(domain, string.IsNullOrWhiteSpace(selector) ? "mail" : selector));
});


api.MapGet("/analytics/dashboard", (HttpContext http, ApiKeyService keys, TrackingService tracking, MailAnalyticsService analytics) =>
{
    var auth = keys.Require(http, "stats.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(new { mail = analytics.Snapshot(), tracking = tracking.Dashboard() });
});

api.MapGet("/analytics/message/{messageId}", (HttpContext http, ApiKeyService keys, TrackingService tracking, string messageId) =>
{
    var auth = keys.Require(http, "stats.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(tracking.GetMessage(messageId));
});

api.MapGet("/analytics/timeline/{messageId}", (HttpContext http, ApiKeyService keys, TrackingService tracking, string messageId) =>
{
    var auth = keys.Require(http, "stats.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(tracking.Timeline(messageId));
});

api.MapPost("/tracking/rewrite", (HttpContext http, ApiKeyService keys, TrackingService tracking, ApiTrackingRewriteRequest request) =>
{
    var auth = keys.Require(http, "mail.write");
    if (!auth.Success) return AuthError(auth);
    if (string.IsNullOrWhiteSpace(request.MessageId)) return Results.BadRequest(new { error = "MessageId is required." });
    return Results.Ok(new { html = tracking.RewriteHtml(request.MessageId, request.Html ?? "") });
});

api.MapGet("/calendar", (HttpContext http, ApiKeyService keys, CalendarService calendar, string email) =>
{
    var auth = keys.Require(http, "calendar.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(calendar.List(email));
});

api.MapPost("/calendar", (HttpContext http, ApiKeyService keys, CalendarService calendar, EventBusService events, string email, CalendarEventEdit model) =>
{
    var auth = keys.Require(http, "calendar.write");
    if (!auth.Success) return AuthError(auth);
    var ev = calendar.Save(email, model);
    events.Publish("calendar.event.saved", new { email, ev.Id, ev.Title, ev.StartLocal, ev.EndLocal }, ev.Id, "calendar");
    return Results.Ok(ev);
});

api.MapPost("/calendar/{id}/invite", (HttpContext http, ApiKeyService keys, CalendarService calendar, EventBusService events, string email, string id) =>
{
    var auth = keys.Require(http, "calendar.write");
    if (!auth.Success) return AuthError(auth);
    var ev = calendar.Get(email, id);
    if (ev is null) return Results.NotFound();
    var result = calendar.SendInvite(email, ev);
    events.Publish("calendar.invite.sent", new { email, ev.Id, ev.Title, ev.Attendees }, ev.Id, "calendar");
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

api.MapPost("/webhooks/test", async (HttpContext http, ApiKeyService keys, WebhookService hooks, ApiWebhookTestRequest request) =>
{
    var auth = keys.Require(http, "webhooks.write");
    if (!auth.Success) return AuthError(auth);
    if (string.IsNullOrWhiteSpace(request.Url)) return Results.BadRequest(new { error = "Url is required." });
    return Results.Ok(await hooks.TestAsync(request.Url, request.Secret));
});

api.MapGet("/webhooks/deliveries", (HttpContext http, ApiKeyService keys, WebhookService hooks, int? take) =>
{
    var auth = keys.Require(http, "webhooks.write");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(hooks.Deliveries(take ?? 100));
});

api.MapGet("/events", (HttpContext http, ApiKeyService keys, EventBusService events, int? take) =>
{
    var auth = keys.Require(http, "stats.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(events.Recent(take ?? 100));
});

api.MapPost("/events/publish", (HttpContext http, ApiKeyService keys, EventBusService events, ApiPublishEventRequest request) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    if (string.IsNullOrWhiteSpace(request.Event)) return Results.BadRequest(new { error = "Event is required." });
    var payload = string.IsNullOrWhiteSpace(request.PayloadJson)
        ? new { manual = true }
        : System.Text.Json.JsonSerializer.Deserialize<object>(request.PayloadJson) ?? new { manual = true };
    return Results.Ok(events.Publish(request.Event, payload, request.AggregateId, request.Mailbox));
});



api.MapGet("/tenants", (HttpContext http, ApiKeyService keys, TenantService tenants) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(tenants.ListTenants().Select(x => new { x.Id, x.Name, x.Slug, x.Enabled, x.Plan, x.Quota, domains = x.Domains.Count, apiKeys = x.ApiKeys.Count, x.CreatedUtc, x.UpdatedUtc }));
});

api.MapGet("/tenants/{tenantId}", (HttpContext http, ApiKeyService keys, TenantService tenants, string tenantId) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    var tenant = tenants.GetTenant(tenantId);
    return tenant is null ? Results.NotFound() : Results.Ok(tenant);
});

api.MapPost("/tenants", (HttpContext http, ApiKeyService keys, TenantService tenants, TenantEditRequest request) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(tenants.SaveTenant(request));
});

api.MapDelete("/tenants/{tenantId}", (HttpContext http, ApiKeyService keys, TenantService tenants, string tenantId) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    tenants.DeleteTenant(tenantId);
    return Results.Ok(new { ok = true });
});

api.MapPost("/tenants/{tenantId}/domains", (HttpContext http, ApiKeyService keys, TenantService tenants, string tenantId, TenantDomainRequest request) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    try { return Results.Ok(tenants.AddDomain(tenantId, request.Domain)); }
    catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
});

api.MapPost("/tenants/{tenantId}/domains/{domain}/verify", (HttpContext http, ApiKeyService keys, TenantService tenants, string tenantId, string domain) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    try { return Results.Ok(tenants.VerifyDomain(tenantId, domain)); }
    catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
});

api.MapGet("/tenants/{tenantId}/domains/{domain}/dns", (HttpContext http, ApiKeyService keys, TenantService tenants, string tenantId, string domain) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    try { return Results.Ok(tenants.GetDnsRecords(tenantId, domain)); }
    catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
});

api.MapGet("/tenants/{tenantId}/api-keys", (HttpContext http, ApiKeyService keys, TenantService tenants, string tenantId) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    var tenant = tenants.GetTenant(tenantId);
    return tenant is null ? Results.NotFound() : Results.Ok(tenant.ApiKeys.Select(x => new { x.Id, x.Name, Key = MaskKey(x.Key), x.Scopes, x.Enabled, x.RateLimitPerMinute, x.CreatedUtc }));
});

api.MapPost("/tenants/{tenantId}/api-keys", (HttpContext http, ApiKeyService keys, TenantService tenants, string tenantId, TenantApiKeyCreateRequest request) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    try { return Results.Ok(tenants.CreateApiKey(tenantId, request)); }
    catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
});

api.MapDelete("/tenants/{tenantId}/api-keys/{keyId}", (HttpContext http, ApiKeyService keys, TenantService tenants, string tenantId, string keyId) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    try { tenants.DeleteApiKey(tenantId, keyId); return Results.Ok(new { ok = true }); }
    catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
});

api.MapGet("/tenants/{tenantId}/analytics", (HttpContext http, ApiKeyService keys, TenantService tenants, string tenantId) =>
{
    var auth = keys.Require(http, "analytics.read");
    if (!auth.Success) return AuthError(auth);
    try { return Results.Ok(tenants.GetAnalytics(tenantId)); }
    catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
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


api.MapGet("/security/overview", (HttpContext http, ApiKeyService keys, SecurityComplianceService security, string? tenantId) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(security.GetOverview(tenantId));
});

api.MapGet("/security/dlp/rules", (HttpContext http, ApiKeyService keys, SecurityComplianceService security, string? tenantId) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(security.ListDlpRules(tenantId));
});

api.MapPost("/security/dlp/rules", (HttpContext http, ApiKeyService keys, SecurityComplianceService security, DlpRuleEditModel request, string? tenantId) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(security.SaveDlpRule(tenantId, request));
});

api.MapPost("/security/dlp/scan", (HttpContext http, ApiKeyService keys, SecurityComplianceService security, DlpScanRequest request) =>
{
    var auth = keys.Require(http, "mail.write");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(security.ScanDlp(request.TenantId, request));
});

api.MapPost("/security/attachments/scan", (HttpContext http, ApiKeyService keys, SecurityComplianceService security, AttachmentScanRequest request) =>
{
    var auth = keys.Require(http, "mail.write");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(security.ScanAttachments(request.TenantId, request));
});

api.MapPost("/security/crypto/encrypt", (HttpContext http, ApiKeyService keys, SecurityComplianceService security, CryptoRequest request) =>
{
    var auth = keys.Require(http, "mail.write");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(security.Encrypt(request.TenantId, request));
});

api.MapPost("/security/crypto/decrypt", (HttpContext http, ApiKeyService keys, SecurityComplianceService security, CryptoDecryptRequest request) =>
{
    var auth = keys.Require(http, "mail.read");
    if (!auth.Success) return AuthError(auth);
    try { return Results.Ok(new { text = security.Decrypt(request.TenantId, request.Envelope, request.Actor) }); }
    catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
});

api.MapPost("/security/crypto/rotate-key", (HttpContext http, ApiKeyService keys, SecurityComplianceService security, string? tenantId) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(security.RotateKey(tenantId, "api"));
});

api.MapGet("/security/quarantine", (HttpContext http, ApiKeyService keys, SecurityComplianceService security, string? tenantId) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(security.ListQuarantine(tenantId));
});

api.MapPost("/security/quarantine/{id}/release", (HttpContext http, ApiKeyService keys, SecurityComplianceService security, string id, string? tenantId) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    return security.ReleaseQuarantine(tenantId, id, "api") ? Results.Ok(new { ok = true }) : Results.NotFound(new { error = "Quarantine item not found." });
});

api.MapGet("/security/audit", (HttpContext http, ApiKeyService keys, SecurityComplianceService security, string? tenantId, int? take) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(security.ListAudit(tenantId, take ?? 200));
});

api.MapPost("/security/journal", (HttpContext http, ApiKeyService keys, SecurityComplianceService security, JournalRequest request) =>
{
    var auth = keys.Require(http, "mail.write");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(security.Journal(request.TenantId, request));
});

api.MapGet("/security/journal", (HttpContext http, ApiKeyService keys, SecurityComplianceService security, string? tenantId) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(security.ListJournal(tenantId));
});

api.MapGet("/security/legalhold", (HttpContext http, ApiKeyService keys, SecurityComplianceService security, string? tenantId) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(security.ListLegalHolds(tenantId));
});

api.MapPost("/security/legalhold", (HttpContext http, ApiKeyService keys, SecurityComplianceService security, LegalHoldRequest request) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(security.AddLegalHold(request.TenantId, request));
});

api.MapDelete("/security/legalhold/{messageId}", (HttpContext http, ApiKeyService keys, SecurityComplianceService security, string messageId, string? tenantId) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    return security.RemoveLegalHold(tenantId, messageId, "api") ? Results.Ok(new { ok = true }) : Results.NotFound(new { error = "Legal hold not found." });
});

api.MapPost("/security/zero-trust/evaluate", (HttpContext http, ApiKeyService keys, SecurityComplianceService security, ZeroTrustRequest request) =>
{
    var auth = keys.Require(http, "admin");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(security.EvaluateZeroTrust(request.TenantId, request));
});


var v1 = app.MapGroup("/v1").WithTags("Public API");

v1.MapPost("/send", async (HttpContext http, ApiKeyService keys, PublicApiService publicApi, PublicSendRequest request, CancellationToken ct) =>
{
    var auth = keys.RequireTenant(http, "mail.send");
    if (!auth.Success) return AuthError(auth);
    try { return Results.Ok(await publicApi.SendAsync(auth, request, ct)); }
    catch (FormatException ex) { return Results.BadRequest(new { error = "Invalid attachment base64.", detail = ex.Message }); }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
})
.WithName("SendMessage")
.WithSummary("Send a single message or run it in sandbox mode.");

v1.MapPost("/send/bulk", async (HttpContext http, ApiKeyService keys, PublicApiService publicApi, PublicBulkSendRequest request, CancellationToken ct) =>
{
    var auth = keys.RequireTenant(http, "mail.send");
    if (!auth.Success) return AuthError(auth);
    try { return Results.Ok(await publicApi.SendBulkAsync(auth, request, ct)); }
    catch (FormatException ex) { return Results.BadRequest(new { error = "Invalid attachment base64.", detail = ex.Message }); }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
})
.WithName("SendBulk")
.WithSummary("Send up to 1000 messages in one request.");

v1.MapPost("/campaigns", (HttpContext http, ApiKeyService keys, PublicApiService publicApi, PublicCampaignRequest request) =>
{
    var auth = keys.RequireTenant(http, "campaigns.write");
    if (!auth.Success) return AuthError(auth);
    try { return Results.Ok(publicApi.CreateCampaign(auth, request)); }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
})
.WithName("CreateCampaign")
.WithSummary("Create a public API campaign descriptor.");

v1.MapGet("/messages/{id}", (HttpContext http, ApiKeyService keys, PublicApiService publicApi, string id) =>
{
    var auth = keys.RequireTenant(http, "mail.read");
    if (!auth.Success) return AuthError(auth);
    var item = publicApi.GetMessage(id);
    return item is null ? Results.NotFound(new { error = "Message not found." }) : Results.Ok(item);
})
.WithName("GetMessage")
.WithSummary("Read queue/tracking status for a message id.");

v1.MapGet("/events", (HttpContext http, ApiKeyService keys, EventBusService events, int? take) =>
{
    var auth = keys.RequireTenant(http, "events.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(events.Recent(Math.Clamp(take ?? 100, 1, 1000)));
})
.WithName("GetEvents")
.WithSummary("Read recent public/server events.");

v1.MapGet("/analytics", (HttpContext http, ApiKeyService keys, PublicApiService publicApi) =>
{
    var auth = keys.RequireTenant(http, "analytics.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(publicApi.GetAnalytics());
})
.WithName("GetAnalytics")
.WithSummary("Read public API analytics snapshot.");

v1.MapGet("/docs", () => Results.File(Path.Combine(app.Environment.WebRootPath, "docs", "public-api.md"), "text/markdown; charset=utf-8"));
v1.MapGet("/sdk/{language}", IResult (string language) =>
{
    var file = language.ToLowerInvariant() switch
    {
        "csharp" or "cs" or "c#" => "ghmail-sdk.cs",
        "typescript" or "ts" or "javascript" or "js" => "ghmail-sdk.ts",
        "python" or "py" => "ghmail_sdk.py",
        "php" => "ghmail-sdk.php",
        _ => ""
    };
    if (string.IsNullOrWhiteSpace(file)) return Results.NotFound(new { error = "Supported SDKs: csharp, typescript, python, php." });
    return Results.File(Path.Combine(app.Environment.WebRootPath, "sdk", file), "text/plain; charset=utf-8", file);
});



var deliverabilityApi = app.MapGroup("/api/deliverability").WithTags("Deliverability Engine");

deliverabilityApi.MapGet("/dashboard", (HttpContext http, ApiKeyService keys, DeliverabilityEngineService engine) =>
{
    var auth = keys.Require(http, "stats.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(engine.Dashboard());
});

deliverabilityApi.MapPost("/auth-check", async (HttpContext http, ApiKeyService keys, DeliverabilityEngineService engine, ApiAuthCheckRequest request, CancellationToken ct) =>
{
    var auth = keys.Require(http, "mail.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(await engine.AuthenticateAsync(request.MailFrom, request.HeloDomain, request.RemoteIp, request.RawHeaders ?? string.Empty, request.Body ?? string.Empty, ct));
});

deliverabilityApi.MapPost("/bounce/classify", (HttpContext http, ApiKeyService keys, DeliverabilityEngineService engine, ApiBounceClassifyRequest request) =>
{
    var auth = keys.Require(http, "mail.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(engine.ClassifyBounce(request.SmtpCode, request.EnhancedCode ?? string.Empty, request.Text ?? string.Empty));
});

deliverabilityApi.MapPost("/retry/decide", (HttpContext http, ApiKeyService keys, DeliverabilityEngineService engine, ApiRetryDecisionRequest request) =>
{
    var auth = keys.Require(http, "mail.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(engine.DecideRetry(request.SmtpCode, request.Attempt, request.Domain));
});

deliverabilityApi.MapPost("/warmup/{domain}", (HttpContext http, ApiKeyService keys, DeliverabilityEngineService engine, string domain, string? ipPool) =>
{
    var auth = keys.Require(http, "mail.write");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(engine.StartWarmup(domain, string.IsNullOrWhiteSpace(ipPool) ? "default" : ipPool));
});

deliverabilityApi.MapGet("/warmup/{domain}", (HttpContext http, ApiKeyService keys, DeliverabilityEngineService engine, string domain) =>
{
    var auth = keys.Require(http, "stats.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(engine.GetWarmupSchedule(domain));
});

deliverabilityApi.MapPost("/suppress", (HttpContext http, ApiKeyService keys, DeliverabilityEngineService engine, ApiSuppressRequest request) =>
{
    var auth = keys.Require(http, "mail.write");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(engine.Suppress(request.Email, request.Reason, request.Source ?? "api"));
});

deliverabilityApi.MapGet("/suppressions", (HttpContext http, ApiKeyService keys, DeliverabilityEngineService engine, string? domain) =>
{
    var auth = keys.Require(http, "mail.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(engine.Suppressions(domain));
});

deliverabilityApi.MapPost("/fbl", (HttpContext http, ApiKeyService keys, DeliverabilityEngineService engine, ApiFblRequest request) =>
{
    var auth = keys.Require(http, "mail.write");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(engine.IngestFeedbackLoop(request.Provider, request.Recipient, request.ComplaintType, request.MessageId));
});

var phase17Api = app.MapGroup("/v1").WithTags("Mail Intelligence / Compliance");

phase17Api.MapGet("/security/events", (HttpContext http, ApiKeyService keys, SecurityCenterService security) =>
{
    var auth = keys.RequireTenant(http, "stats.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(security.Events());
})
.WithName("GetSecurityEvents")
.WithSummary("Read Security Center events.");

phase17Api.MapGet("/security/dashboard", (HttpContext http, ApiKeyService keys, SecurityCenterService security, DlpEngineService dlp, ArchiveVaultService vault, ComplianceLayerService compliance) =>
{
    var auth = keys.RequireTenant(http, "stats.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(security.Dashboard(dlp, vault, compliance));
});

phase17Api.MapPost("/security/phishing/check", (HttpContext http, ApiKeyService keys, MailIntelligenceService intelligence, SecurityCenterService security, ApiIntelligenceAnalyzeRequest request) =>
{
    var auth = keys.RequireTenant(http, "mail.read");
    if (!auth.Success) return AuthError(auth);
    var report = intelligence.Analyze(request.From, request.Subject, request.Body, request.RawHeaders);
    if (report.PhishingProbability >= 45)
        security.Record("phishing.detected", report.PhishingProbability >= 75 ? "high" : "medium", request.From, $"Phishing probability {report.PhishingProbability}% for subject '{request.Subject}'.");
    return Results.Ok(report);
});

phase17Api.MapPost("/security/abuse/analyze", (HttpContext http, ApiKeyService keys, AbusePreventionService abuse, SecurityCenterService security, ApiAbuseAnalyzeRequest request) =>
{
    var auth = keys.RequireTenant(http, "stats.read");
    if (!auth.Success) return AuthError(auth);
    var signal = abuse.AnalyzeSendingPattern(request.Tenant, request.Ip, request.Domain, request.MessagesLastMinute, request.UniqueRecipients, request.Failures);
    if (signal.Score >= 50)
        security.Record("abuse.detected", signal.Score >= 75 ? "high" : "medium", request.Tenant, $"{signal.Kind}: {signal.Score}% from {signal.Ip}/{signal.Domain}.", request.Tenant);
    return Results.Ok(signal);
});

phase17Api.MapGet("/compliance/audit", (HttpContext http, ApiKeyService keys, ComplianceLayerService compliance, string? tenant) =>
{
    var auth = keys.RequireTenant(http, "stats.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(compliance.AuditLog(tenant));
});

phase17Api.MapPost("/compliance/retention", (HttpContext http, ApiKeyService keys, ComplianceLayerService compliance, ApiRetentionPolicyRequest request) =>
{
    var auth = keys.RequireTenant(http, "mail.write");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(compliance.UpsertPolicy(request.Id ?? "", request.Name, request.RetentionDays, request.RetentionLockEnabled, request.Description ?? ""));
});

phase17Api.MapGet("/compliance/retention", (HttpContext http, ApiKeyService keys, ComplianceLayerService compliance) =>
{
    var auth = keys.RequireTenant(http, "stats.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(compliance.Policies());
});

phase17Api.MapPost("/compliance/legal-hold", (HttpContext http, ApiKeyService keys, ComplianceLayerService compliance, ApiLegalHoldRequest request) =>
{
    var auth = keys.RequireTenant(http, "mail.write");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(compliance.CreateHold(request.Mailbox, request.Reason, request.CreatedBy, request.ExpiresUtc));
});

phase17Api.MapPost("/compliance/gdpr/export", (HttpContext http, ApiKeyService keys, ComplianceLayerService compliance, ApiGdprSubjectRequest request) =>
{
    var auth = keys.RequireTenant(http, "mail.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(compliance.ExportSubject(request.Email));
});

phase17Api.MapPost("/compliance/gdpr/delete", (HttpContext http, ApiKeyService keys, ComplianceLayerService compliance, ApiGdprDeleteRequest request) =>
{
    var auth = keys.RequireTenant(http, "mail.write");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(compliance.DeleteSubject(request.Email, request.DryRun));
});

phase17Api.MapPost("/archive/seal", (HttpContext http, ApiKeyService keys, ArchiveVaultService archive, ComplianceLayerService compliance, ApiArchiveSealRequest request) =>
{
    var auth = keys.RequireTenant(http, "mail.write");
    if (!auth.Success) return AuthError(auth);
    var obj = archive.Seal(request.MessageId, request.Mailbox, request.Subject, request.RawContent, request.RetentionDays);
    compliance.Audit("api", "archive.locked", $"WORM object {obj.Id} sealed.", messageId: request.MessageId);
    return Results.Ok(obj);
});

phase17Api.MapPost("/archive/search", (HttpContext http, ApiKeyService keys, ArchiveVaultService archive, ApiArchiveSearchRequest request) =>
{
    var auth = keys.RequireTenant(http, "mail.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(archive.Search(request.Query));
});

phase17Api.MapGet("/archive/integrity", (HttpContext http, ApiKeyService keys, ArchiveVaultService archive) =>
{
    var auth = keys.RequireTenant(http, "stats.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(archive.Integrity());
});

phase17Api.MapPost("/dlp/scan", (HttpContext http, ApiKeyService keys, DlpEngineService dlp, SecurityCenterService security, ApiDlpScanRequest request) =>
{
    var auth = keys.RequireTenant(http, "mail.read");
    if (!auth.Success) return AuthError(auth);
    var result = dlp.Scan(request.Content, request.Source ?? "api", request.MessageId);
    if (result.Count > 0)
        security.Record("dlp.violation", result.MaxSeverity >= 90 ? "critical" : "high", request.Source ?? "api", $"DLP findings: {result.Count}; max severity {result.MaxSeverity}.");
    return Results.Ok(result);
});

phase17Api.MapGet("/dlp/findings", (HttpContext http, ApiKeyService keys, DlpEngineService dlp) =>
{
    var auth = keys.RequireTenant(http, "stats.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(dlp.Findings());
});

phase17Api.MapPost("/intelligence/analyze", (HttpContext http, ApiKeyService keys, MailIntelligenceService intelligence, ApiIntelligenceAnalyzeRequest request) =>
{
    var auth = keys.RequireTenant(http, "mail.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(intelligence.Analyze(request.From, request.Subject, request.Body, request.RawHeaders));
});

var haApi = api.MapGroup("/ha");

haApi.MapGet("/snapshot", (HttpContext http, ApiKeyService keys, HighAvailabilityService ha) =>
{
    var auth = keys.RequireTenant(http, "stats.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(ha.Snapshot());
});

haApi.MapPost("/heartbeat", (HttpContext http, ApiKeyService keys, HighAvailabilityService ha, ApiHaHeartbeatRequest request) =>
{
    var auth = keys.RequireTenant(http, "stats.write");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(ha.Heartbeat(request.Node, request.Region, request.Role, request.Roles));
});

haApi.MapGet("/failover/plan", (HttpContext http, ApiKeyService keys, HighAvailabilityService ha, string? failedNode) =>
{
    var auth = keys.RequireTenant(http, "stats.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(ha.BuildFailoverPlan(failedNode));
});

haApi.MapPost("/failover/promote", (HttpContext http, ApiKeyService keys, HighAvailabilityService ha, ApiHaFailoverRequest request) =>
{
    var auth = keys.RequireTenant(http, "stats.write");
    if (!auth.Success) return AuthError(auth);
    if (string.IsNullOrWhiteSpace(request.FailedNode)) return Results.BadRequest(new { error = "FailedNode is required." });
    return Results.Ok(ha.Promote(request.FailedNode));
});

api.MapGet("/storage/stats", (HttpContext http, ApiKeyService keys, ObjectStorageService storage) =>
{
    var auth = keys.RequireTenant(http, "stats.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(storage.GetStats());
});

api.MapGet("/storage/providers", (HttpContext http, ApiKeyService keys, ObjectStorageService storage) =>
{
    var auth = keys.RequireTenant(http, "stats.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(storage.Providers());
});

api.MapGet("/storage/objects", (HttpContext http, ApiKeyService keys, ObjectStorageService storage, string? tenant, StorageTier? tier) =>
{
    var auth = keys.RequireTenant(http, "stats.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(storage.ListObjects(tenant, tier));
});

api.MapGet("/storage/object/{id}", (HttpContext http, ApiKeyService keys, ObjectStorageService storage, string id) =>
{
    var auth = keys.RequireTenant(http, "stats.read");
    if (!auth.Success) return AuthError(auth);
    var item = storage.GetObject(id);
    return item is null ? Results.NotFound() : Results.Ok(item);
});

api.MapPost("/storage/object", async (HttpContext http, ApiKeyService keys, ObjectStorageService storage, ApiStoragePutRequest request, CancellationToken ct) =>
{
    var auth = keys.RequireTenant(http, "storage.write");
    if (!auth.Success) return AuthError(auth);
    if (string.IsNullOrWhiteSpace(request.Base64)) return Results.BadRequest(new { error = "Base64 is required." });
    try
    {
        var payload = Convert.FromBase64String(request.Base64);
        var item = await storage.PutObjectAsync(request.Tenant, request.FileName, request.ContentType, payload, request.Tier, request.Compression, request.Encrypt, ct);
        return Results.Ok(item);
    }
    catch (FormatException ex)
    {
        return Results.BadRequest(new { error = "Invalid base64 payload.", detail = ex.Message });
    }
});

api.MapPost("/storage/tier/{id}", (HttpContext http, ApiKeyService keys, ObjectStorageService storage, string id, ApiStorageTierRequest request) =>
{
    var auth = keys.RequireTenant(http, "storage.write");
    if (!auth.Success) return AuthError(auth);
    var item = storage.MoveToTier(id, request.Tier);
    return item is null ? Results.NotFound() : Results.Ok(item);
});

api.MapPost("/storage/restore/{id}", (HttpContext http, ApiKeyService keys, ObjectStorageService storage, string id, ApiStorageRestoreRequest request) =>
{
    var auth = keys.RequireTenant(http, "storage.write");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(storage.Restore(id, request.TargetTier));
});

api.MapGet("/storage/jobs", (HttpContext http, ApiKeyService keys, ObjectStorageService storage) =>
{
    var auth = keys.RequireTenant(http, "stats.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(storage.Jobs());
});

api.MapGet("/storage/policies", (HttpContext http, ApiKeyService keys, ObjectStorageService storage) =>
{
    var auth = keys.RequireTenant(http, "stats.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(storage.Policies());
});

api.MapPost("/storage/lifecycle/run", (HttpContext http, ApiKeyService keys, ObjectStorageService storage) =>
{
    var auth = keys.RequireTenant(http, "storage.write");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(new { changed = storage.RunLifecycle() });
});


static IResult AuthError(ApiAuthResult auth) => Results.Json(new { error = auth.Error }, statusCode: auth.StatusCode);
static string MaskKey(string key) => key.Length <= 8 ? "********" : key[..4] + "..." + key[^4..];

app.MapHub<ClusterHub>("/clusterHub");

app.MapRazorComponents<App>().AddInteractiveServerRenderMode();


var cloudApi = api.MapGroup("/cloud");

cloudApi.MapGet("/status", (HttpContext http, ApiKeyService keys, CloudControlPlaneService cloud) =>
{
    var auth = keys.RequireTenant(http, "stats.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(cloud.Snapshot());
});

cloudApi.MapGet("/regions", (HttpContext http, ApiKeyService keys, CloudControlPlaneService cloud) =>
{
    var auth = keys.RequireTenant(http, "stats.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(cloud.Snapshot().Regions);
});

cloudApi.MapGet("/billing", (HttpContext http, ApiKeyService keys, CloudControlPlaneService cloud) =>
{
    var auth = keys.RequireTenant(http, "stats.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(cloud.Billing());
});

cloudApi.MapPost("/provision", (HttpContext http, ApiKeyService keys, CloudControlPlaneService cloud, ApiCloudProvisionRequest request) =>
{
    var auth = keys.RequireTenant(http, "admin.write");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(cloud.Provision(request.Tenant, request.Region, request.Plan));
});

cloudApi.MapPost("/scale", (HttpContext http, ApiKeyService keys, CloudControlPlaneService cloud, ApiCloudScaleRequest request) =>
{
    var auth = keys.RequireTenant(http, "admin.write");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(cloud.Scale(request.Kind, request.Region, request.DesiredReplicas, request.Reason));
});

cloudApi.MapPost("/failover", (HttpContext http, ApiKeyService keys, CloudControlPlaneService cloud, ApiCloudFailoverRequest request) =>
{
    var auth = keys.RequireTenant(http, "admin.write");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(cloud.Failover(request.TargetRegion));
});

var telemetryApi = api.MapGroup("/telemetry");
telemetryApi.MapGet("/metrics", (HttpContext http, ApiKeyService keys, TelemetryService telemetry, string? name, string? region) =>
{
    var auth = keys.RequireTenant(http, "analytics.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(telemetry.GetMetrics(name, region));
});

telemetryApi.MapGet("/traces", (HttpContext http, ApiKeyService keys, TelemetryService telemetry, string? messageId, string? pipeline) =>
{
    var auth = keys.RequireTenant(http, "analytics.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(telemetry.GetTraces(messageId, pipeline));
});

telemetryApi.MapGet("/logs", (HttpContext http, ApiKeyService keys, TelemetryService telemetry, string? severity, string? tenant, string? messageId) =>
{
    var auth = keys.RequireTenant(http, "analytics.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(telemetry.GetLogs(severity, tenant, messageId));
});

telemetryApi.MapGet("/slo", (HttpContext http, ApiKeyService keys, TelemetryService telemetry) =>
{
    var auth = keys.RequireTenant(http, "analytics.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(telemetry.EvaluateSlos());
});

telemetryApi.MapGet("/anomalies", (HttpContext http, ApiKeyService keys, TelemetryService telemetry, string? type) =>
{
    var auth = keys.RequireTenant(http, "analytics.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(telemetry.GetAnomalies(type));
});

telemetryApi.MapGet("/snapshot", (HttpContext http, ApiKeyService keys, TelemetryService telemetry) =>
{
    var auth = keys.RequireTenant(http, "analytics.read");
    if (!auth.Success) return AuthError(auth);
    return Results.Ok(telemetry.GetSnapshot());
});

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

public sealed class ApiDeliverabilityRequest
{
    public string From { get; set; } = "";
    public string? Subject { get; set; }
    public string? Body { get; set; }
    public string? RawHeaders { get; set; }
}

public sealed class ApiWebhookRequest
{
    public string Url { get; set; } = "";
    public string Events { get; set; } = "*";
    public string? Secret { get; set; }
}

public sealed class ApiWebhookTestRequest
{
    public string Url { get; set; } = "";
    public string? Secret { get; set; }
}

public sealed class ApiPublishEventRequest
{
    public string Event { get; set; } = "";
    public string? AggregateId { get; set; }
    public string? Mailbox { get; set; }
    public string? PayloadJson { get; set; }
}

public sealed class ApiTrackingRewriteRequest
{
    public string MessageId { get; set; } = "";
    public string? Html { get; set; }
}

public sealed class ApiCreateKeyRequest
{
    public string? Name { get; set; }
    public string? Scopes { get; set; }
    public int RateLimitPerMinute { get; set; }
}


public sealed class ApiAuthCheckRequest
{
    public string MailFrom { get; set; } = "sender@example.com";
    public string HeloDomain { get; set; } = "example.com";
    public string RemoteIp { get; set; } = "127.0.0.1";
    public string? RawHeaders { get; set; }
    public string? Body { get; set; }
}

public sealed class ApiBounceClassifyRequest
{
    public string SmtpCode { get; set; } = "450";
    public string? EnhancedCode { get; set; }
    public string? Text { get; set; }
}

public sealed class ApiRetryDecisionRequest
{
    public string SmtpCode { get; set; } = "421";
    public int Attempt { get; set; } = 1;
    public string Domain { get; set; } = "example.com";
}

public sealed class ApiSuppressRequest
{
    public string Email { get; set; } = "user@example.com";
    public SuppressionReason Reason { get; set; } = SuppressionReason.ManualBlocked;
    public string? Source { get; set; }
}

public sealed class ApiFblRequest
{
    public string Provider { get; set; } = "gmail";
    public string Recipient { get; set; } = "user@example.com";
    public string ComplaintType { get; set; } = "abuse";
    public string MessageId { get; set; } = "";
}


public sealed class ApiIntelligenceAnalyzeRequest
{
    public string From { get; set; } = "sender@example.com";
    public string Subject { get; set; } = "Security check";
    public string Body { get; set; } = "Hello";
    public string? RawHeaders { get; set; }
}

public sealed class ApiDlpScanRequest
{
    public string Content { get; set; } = "";
    public string? Source { get; set; }
    public string? MessageId { get; set; }
}

public sealed class ApiArchiveSealRequest
{
    public string MessageId { get; set; } = Guid.NewGuid().ToString("N");
    public string Mailbox { get; set; } = "archive@example.com";
    public string Subject { get; set; } = "Archived message";
    public string RawContent { get; set; } = "";
    public int RetentionDays { get; set; } = 365;
}

public sealed class ApiArchiveSearchRequest
{
    public string? Query { get; set; }
}

public sealed class ApiRetentionPolicyRequest
{
    public string? Id { get; set; }
    public string Name { get; set; } = "Default";
    public int RetentionDays { get; set; } = 365;
    public bool RetentionLockEnabled { get; set; } = true;
    public string? Description { get; set; }
}

public sealed class ApiLegalHoldRequest
{
    public string Mailbox { get; set; } = "user@example.com";
    public string Reason { get; set; } = "Investigation";
    public string CreatedBy { get; set; } = "admin";
    public DateTimeOffset? ExpiresUtc { get; set; }
}

public sealed class ApiGdprSubjectRequest
{
    public string Email { get; set; } = "user@example.com";
}

public sealed class ApiGdprDeleteRequest
{
    public string Email { get; set; } = "user@example.com";
    public bool DryRun { get; set; } = true;
}

public sealed class ApiHaHeartbeatRequest
{
    public string? Node { get; set; }
    public string? Region { get; set; }
    public string? Role { get; set; }
    public string? Roles { get; set; }
}

public sealed class ApiHaFailoverRequest
{
    public string FailedNode { get; set; } = "";
}

public sealed class ApiAbuseAnalyzeRequest
{
    public string Tenant { get; set; } = "default";
    public string Ip { get; set; } = "127.0.0.1";
    public string Domain { get; set; } = "example.com";
    public int MessagesLastMinute { get; set; } = 100;
    public int UniqueRecipients { get; set; } = 500;
    public int Failures { get; set; } = 3;
}

public sealed class ApiStoragePutRequest
{
    public string Tenant { get; set; } = "default";
    public string FileName { get; set; } = "blob.bin";
    public string ContentType { get; set; } = "application/octet-stream";
    public string Base64 { get; set; } = "";
    public StorageTier Tier { get; set; } = StorageTier.Hot;
    public CompressionModeKind Compression { get; set; } = CompressionModeKind.GZip;
    public bool Encrypt { get; set; } = true;
}

public sealed class ApiStorageTierRequest
{
    public StorageTier Tier { get; set; } = StorageTier.Warm;
}

public sealed class ApiStorageRestoreRequest
{
    public StorageTier TargetTier { get; set; } = StorageTier.Hot;
}


public sealed class ApiCloudProvisionRequest
{
    public string Tenant { get; set; } = "new-tenant";
    public string Region { get; set; } = "eu-west";
    public TenantPlanKind Plan { get; set; } = TenantPlanKind.Pro;
}

public sealed class ApiCloudScaleRequest
{
    public WorkerKind Kind { get; set; } = WorkerKind.Queue;
    public string Region { get; set; } = "eu-west";
    public int DesiredReplicas { get; set; } = 3;
    public string? Reason { get; set; }
}

public sealed class ApiCloudFailoverRequest
{
    public string TargetRegion { get; set; } = "us-east";
}
