
namespace GH.MailServer.Cluster.Persistence;

using System.Text.Json;

public class WriteAheadLog
{
    private readonly string _path;

    public WriteAheadLog(string path)
    {
        _path = path;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    }

    public async Task AppendAsync(object entry)
    {
        var json = JsonSerializer.Serialize(entry);
        await File.AppendAllTextAsync(_path, json + "\n");
    }

    public IEnumerable<string> ReadAll()
    {
        if (!File.Exists(_path)) yield break;

        foreach (var line in File.ReadAllLines(_path))
            yield return line;
    }
}
