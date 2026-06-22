
namespace GH.MailServer.Cluster;

public class MailSyncService
{
    // stub replication engine

    public Task ReplicateAsync(string mailbox, string message)
    {
        // future: distributed replication
        return Task.CompletedTask;
    }
}
