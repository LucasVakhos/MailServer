
namespace GH.MailServer.Search;

public class MailIndex
{
    private readonly Dictionary<string, List<string>> _index = new();

    public void Add(string messageId, string content)
    {
        foreach (var word in content.Split(' '))
        {
            if(!_index.ContainsKey(word))
                _index[word] = new List<string>();

            _index[word].Add(messageId);
        }
    }

    public List<string> Search(string query)
    {
        return _index.ContainsKey(query)
            ? _index[query]
            : new List<string>();
    }
}
