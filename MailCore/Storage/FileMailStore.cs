
using System.Text.Json;

public class FileMailStore
{
    private readonly string _file = "maildb.json";

    public List<MailEntity> Load()
    {
        if (!File.Exists(_file)) return new();
        return JsonSerializer.Deserialize<List<MailEntity>>(File.ReadAllText(_file));
    }

    public void Save(MailEntity mail)
    {
        var list = Load();
        list.Add(mail);
        File.WriteAllText(_file, JsonSerializer.Serialize(list));
    }
}
