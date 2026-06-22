using Microsoft.AspNetCore.SignalR;
using GH.MailServer.Web.Hubs;

namespace GH.MailServer.Web.Services.Cluster;

public class ClusterRealtimeService
{
    private readonly IHubContext<ClusterHub> _hub;

    public ClusterRealtimeService(IHubContext<ClusterHub> hub)
    {
        _hub = hub;
    }

    public async Task PushMetrics(ClusterMetricsView metrics)
    {
        await _hub.Clients.Group("cluster").SendAsync("metrics", metrics);
        await _hub.Clients.Group("cluster").SendAsync("QueueUpdated", metrics.Pending);
        await _hub.Clients.Group("cluster").SendAsync("RejectsUpdated", metrics.RblRejects + metrics.SpfRejects + metrics.DmarcRejects);
        await _hub.Clients.Group("cluster").SendAsync("SmtpStatus", metrics.UpdatedUtc > DateTimeOffset.UtcNow.AddMinutes(-5) || metrics.Connections > 0);
    }

    public Task PushQueue(int count) => _hub.Clients.Group("cluster").SendAsync("QueueUpdated", count);
    public Task PushRejects(long count) => _hub.Clients.Group("cluster").SendAsync("RejectsUpdated", count);
    public Task PushNodes(int count) => _hub.Clients.Group("cluster").SendAsync("NodeUpdated", count);
    public Task PushSmtpStatus(bool online) => _hub.Clients.Group("cluster").SendAsync("SmtpStatus", online);
}
