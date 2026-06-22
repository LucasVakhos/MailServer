using GH.MailServer.Web.Services.Security;


namespace GH.MailServer.Web.Services;

public class ImapAuthService
{
    private readonly RefreshTokenService _refresh;

    public ImapAuthService(RefreshTokenService refresh)
    {
        _refresh = refresh;
    }

    public bool Login(string user, string pass)
    {
        // DEMO: accept any non-empty
        return !string.IsNullOrWhiteSpace(user) && !string.IsNullOrWhiteSpace(pass);
    }

    public string IssueSessionToken(string user)
    {
        return _refresh.Issue(user);
    }

    public bool ValidateSession(string token, out string user)
    {
        return _refresh.Validate(token, out user);
    }
}
