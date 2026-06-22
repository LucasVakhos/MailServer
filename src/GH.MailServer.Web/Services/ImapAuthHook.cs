using GH.MailServer.Web.Services.Security;


namespace GH.MailServer.Web.Services;

public partial class ImapComplianceService
{
    public bool ImapLogin(string user, string pass)
    {
        return !string.IsNullOrWhiteSpace(user) && !string.IsNullOrWhiteSpace(pass);
    }

    public bool ImapAuthenticateToken(string token, out string user)
    {
        var refresh = new RefreshTokenService();
        return refresh.Validate(token, out user);
    }
}
