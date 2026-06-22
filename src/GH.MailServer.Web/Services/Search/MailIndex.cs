namespace GH.MailServer.Web.Services.Search;

public class MailIndex
{
    private readonly Dictionary<string, List<string>> _index = new(StringComparer.OrdinalIgnoreCase);

    public void Add(string messageId, string? content)
    {
        if (string.IsNullOrWhiteSpace(messageId) || string.IsNullOrWhiteSpace(content))
            return;

        foreach (var raw in content.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var word = raw.Trim().ToLowerInvariant();
            if (word.Length == 0) continue;

            if (!_index.TryGetValue(word, out var list))
            {
                list = new List<string>();
                _index[word] = list;
            }

            if (!list.Contains(messageId))
                list.Add(messageId);
        }
    }

    public List<string> Search(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return new List<string>();

        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var token in query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (_index.TryGetValue(token.ToLowerInvariant(), out var ids))
            {
                foreach (var id in ids)
                    result.Add(id);
            }
        }

        return result.ToList();
    }
}
