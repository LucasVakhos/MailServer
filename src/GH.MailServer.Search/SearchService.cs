
namespace GH.MailServer.Search;

public class SearchService
{
    private readonly MailIndex _index;

    public SearchService(MailIndex index)
    {
        _index = index;
    }

    public List<string> Search(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return new List<string>();

        var tokens = query.ToLower().Split(' ');
        var results = new List<string>();

        foreach (var t in tokens)
        {
            results.AddRange(_index.Search(t));
        }

        return results.Distinct().ToList();
    }
}
