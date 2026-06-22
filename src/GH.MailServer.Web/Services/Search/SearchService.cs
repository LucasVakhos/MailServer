namespace GH.MailServer.Web.Services.Search;

public sealed class SearchService
{
    private readonly MailIndex _index;
    public SearchService(MailIndex index) => _index = index;

    public List<string> Search(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return new List<string>();
        return query.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(_index.Search)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
