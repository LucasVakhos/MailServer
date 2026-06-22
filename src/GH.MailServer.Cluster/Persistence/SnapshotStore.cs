
namespace GH.MailServer.Cluster.Persistence;

using System.Text.Json;

public class SnapshotStore
{
    private readonly string _file;

    public SnapshotStore(string file)
    {
        _file = file;
    }

    public async Task SaveAsync(object state)
    {
        var json = JsonSerializer.Serialize(state);
        await File.WriteAllTextAsync(_file, json);
    }

    public T? Load<T>()
    {
        if (!File.Exists(_file)) return default;
        var json = File.ReadAllText(_file);
        return JsonSerializer.Deserialize<T>(json);
    }
}
