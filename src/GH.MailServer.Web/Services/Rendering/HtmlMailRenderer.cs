
using System.Text.RegularExpressions;

namespace GH.MailServer.Web.Services.Rendering;

public class HtmlMailRenderer
{
    public string Render(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return "";

        // basic sanitization
        html = Regex.Replace(html, "<script.*?>.*?</script>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        html = Regex.Replace(html, "onerror=|onclick=", "", RegexOptions.IgnoreCase);

        return html;
    }
}
