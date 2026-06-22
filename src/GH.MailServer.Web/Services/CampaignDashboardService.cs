using Microsoft.Extensions.Options;

namespace GH.MailServer.Web.Services;

public sealed class CampaignDashboardService(IOptions<WebMailOptions> options)
{
    private readonly WebMailOptions _options = options.Value;
    public IReadOnlyList<CampaignRow> List()
    {
        var dir = Path.GetFullPath(_options.CampaignsPath);
        if (!Directory.Exists(dir)) return [];
        return Directory.EnumerateFiles(dir, "*.json").OrderBy(Path.GetFileName).Select(path => new CampaignRow(Path.GetFileNameWithoutExtension(path), path, File.GetLastWriteTime(path))).ToList();
    }
}
public sealed record CampaignRow(string Id, string Path, DateTime Modified);
