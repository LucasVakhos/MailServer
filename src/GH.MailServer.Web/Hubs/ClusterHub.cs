using Microsoft.AspNetCore.SignalR;

namespace GH.MailServer.Web.Hubs;

public class ClusterHub : Hub
{
    public async Task Subscribe()
    {
        await Groups.AddToGroupAsync(Context.ConnectionId, "cluster");
    }

    public async Task BroadcastQueue(int count)
    {
        await Clients.Group("cluster").SendAsync("QueueUpdated", count);
    }

    public async Task BroadcastRejects(long count)
    {
        await Clients.Group("cluster").SendAsync("RejectsUpdated", count);
    }

    public async Task BroadcastNodes(int count)
    {
        await Clients.Group("cluster").SendAsync("NodeUpdated", count);
    }

    public async Task BroadcastSmtp(bool online)
    {
        await Clients.Group("cluster").SendAsync("SmtpStatus", online);
    }
}
