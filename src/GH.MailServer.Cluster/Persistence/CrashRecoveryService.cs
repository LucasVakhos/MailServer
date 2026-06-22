
namespace GH.MailServer.Cluster.Persistence;

public class CrashRecoveryService
{
    private readonly WriteAheadLog _wal;

    public CrashRecoveryService(WriteAheadLog wal)
    {
        _wal = wal;
    }

    public void Recover(Action<string> apply)
    {
        foreach (var entry in _wal.ReadAll())
        {
            apply(entry);
        }
    }
}
