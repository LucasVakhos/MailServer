namespace GH.MailServer.Web.Services;

public sealed class SessionStore(DomainService domains)
{
    public string CurrentEmail { get; private set; } = "";
    public string Role { get; private set; } = "user";
    public bool IsLoggedIn => !string.IsNullOrWhiteSpace(CurrentEmail);
    public bool IsAdmin => string.Equals(Role, "admin", StringComparison.OrdinalIgnoreCase);

    public bool Login(string loginOrEmail, string password)
    {
        var user = domains.ValidateUser(loginOrEmail, password);
        if (user is null) return false;
        CurrentEmail = user.Email;
        Role = user.Role;
        return true;
    }

    public void Logout()
    {
        CurrentEmail = "";
        Role = "user";
    }
}

public sealed class UsersFile { public List<LocalUser> Users { get; set; } = []; }
public sealed class LocalUser
{
    public string Login { get; set; } = "";
    public string Domain { get; set; } = "";
    public string Password { get; set; } = "";
    public string Role { get; set; } = "user";
    public bool Enabled { get; set; } = true;
    public int QuotaMb { get; set; } = 1024;
    public string Email => $"{Login}@{Domain}";
}

internal static class JsonOptions
{
    public static readonly System.Text.Json.JsonSerializerOptions Default = new(System.Text.Json.JsonSerializerDefaults.Web) { WriteIndented = true };
}
