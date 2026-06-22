using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace GH.MailServer.Web.Services;

public sealed class DomainService(IOptions<WebMailOptions> options, IHostEnvironment host)
{
    private readonly WebMailOptions _options = options.Value;
    private readonly string _contentRoot = host.ContentRootPath;

    public IReadOnlyList<DomainInfo> ListDomains()
    {
        EnsureDefaults();
        return Directory.EnumerateDirectories(GetDomainsRoot())
            .Select(path => LoadDomain(Path.GetFileName(path)!))
            .Where(x => x is not null)
            .Cast<DomainInfo>()
            .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public DomainInfo? GetDomain(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain)) return null;
        EnsureDefaults();
        var normalized = NormalizeDomain(domain);
        var path = GetDomainPath(normalized);
        return Directory.Exists(path) ? LoadDomain(normalized) : null;
    }

    public DomainInfo SaveDomain(DomainEditModel model)
    {
        var name = NormalizeDomain(model.Name);
        if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("Domain name is required.");

        Directory.CreateDirectory(GetDomainPath(name));
        var info = new DomainInfo
        {
            Name = name,
            Enabled = model.Enabled,
            CatchAll = NormalizeEmail(model.CatchAll),
            QuotaMb = model.QuotaMb <= 0 ? 1024 : model.QuotaMb
        };
        SaveDomainInfo(info);
        EnsureDomainFiles(name);
        return info;
    }

    public void DeleteDomain(string domain)
    {
        var name = NormalizeDomain(domain);
        if (string.Equals(name, _options.DefaultDomain, StringComparison.OrdinalIgnoreCase)) return;
        var path = GetDomainPath(name);
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }

    public IReadOnlyList<LocalUser> ListUsers(string? domain = null)
    {
        EnsureDefaults();
        var domains = string.IsNullOrWhiteSpace(domain)
            ? ListDomains().Select(x => x.Name)
            : new[] { NormalizeDomain(domain) }.AsEnumerable();

        return domains.SelectMany(LoadUsers)
            .OrderBy(x => x.Email, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public LocalUser? FindUser(string loginOrEmail)
    {
        if (string.IsNullOrWhiteSpace(loginOrEmail)) return null;
        var email = NormalizeLoginToEmail(loginOrEmail);
        return ListUsers().FirstOrDefault(x => x.Enabled && string.Equals(x.Email, email, StringComparison.OrdinalIgnoreCase));
    }

    public LocalUser? ValidateUser(string loginOrEmail, string password)
    {
        var user = FindUser(loginOrEmail);
        return user is not null && user.Enabled && user.Password == password ? user : null;
    }

    public LocalUser SaveUser(UserEditModel model)
    {
        var domain = NormalizeDomain(model.Domain);
        var login = NormalizeLogin(model.Login);
        if (string.IsNullOrWhiteSpace(domain)) domain = _options.DefaultDomain;
        if (string.IsNullOrWhiteSpace(login)) throw new InvalidOperationException("Login is required.");
        if (GetDomain(domain) is null) SaveDomain(new DomainEditModel { Name = domain, Enabled = true, QuotaMb = 1024 });

        var users = LoadUsers(domain).ToList();
        var existing = users.FirstOrDefault(x => string.Equals(x.Login, login, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            existing = new LocalUser { Login = login, Domain = domain };
            users.Add(existing);
        }

        existing.Password = string.IsNullOrWhiteSpace(model.Password) ? existing.Password : model.Password;
        if (string.IsNullOrWhiteSpace(existing.Password)) existing.Password = "123456";
        existing.Role = string.IsNullOrWhiteSpace(model.Role) ? "user" : model.Role;
        existing.Enabled = model.Enabled;
        existing.QuotaMb = model.QuotaMb <= 0 ? 1024 : model.QuotaMb;

        SaveUsers(domain, users);
        return existing;
    }

    public void DeleteUser(string email)
    {
        var (login, domain) = SplitEmail(NormalizeLoginToEmail(email));
        var users = LoadUsers(domain).Where(x => !string.Equals(x.Login, login, StringComparison.OrdinalIgnoreCase)).ToList();
        SaveUsers(domain, users);
    }

    public IReadOnlyList<AliasInfo> ListAliases(string? domain = null)
    {
        EnsureDefaults();
        var domains = string.IsNullOrWhiteSpace(domain)
            ? ListDomains().Select(x => x.Name)
            : new[] { NormalizeDomain(domain) }.AsEnumerable();

        return domains.SelectMany(LoadAliases)
            .OrderBy(x => x.Source, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public AliasInfo SaveAlias(AliasEditModel model)
    {
        var source = NormalizeEmail(model.Source);
        var target = NormalizeEmail(model.Target);
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(target)) throw new InvalidOperationException("Source and target are required.");

        var (_, domain) = SplitEmail(source.Replace("*@", "catch-all@", StringComparison.OrdinalIgnoreCase));
        if (GetDomain(domain) is null) SaveDomain(new DomainEditModel { Name = domain, Enabled = true, QuotaMb = 1024 });

        var aliases = LoadAliases(domain).ToList();
        var existing = aliases.FirstOrDefault(x => string.Equals(x.Source, source, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            existing = new AliasInfo { Source = source };
            aliases.Add(existing);
        }
        existing.Target = target;
        existing.Enabled = model.Enabled;
        SaveAliases(domain, aliases);
        return existing;
    }

    public void DeleteAlias(string source)
    {
        var normalized = NormalizeEmail(source);
        var (_, domain) = SplitEmail(normalized.Replace("*@", "catch-all@", StringComparison.OrdinalIgnoreCase));
        var aliases = LoadAliases(domain).Where(x => !string.Equals(x.Source, normalized, StringComparison.OrdinalIgnoreCase)).ToList();
        SaveAliases(domain, aliases);
    }

    public string ResolveRecipient(string recipientEmail)
    {
        EnsureDefaults();
        var email = NormalizeEmail(recipientEmail);
        var (login, domain) = SplitEmail(email);
        var domainInfo = GetDomain(domain);
        if (domainInfo is null || !domainInfo.Enabled) return email;

        var alias = LoadAliases(domain).FirstOrDefault(x => x.Enabled && string.Equals(x.Source, email, StringComparison.OrdinalIgnoreCase));
        if (alias is not null) return alias.Target;

        if (LoadUsers(domain).Any(x => x.Enabled && string.Equals(x.Login, login, StringComparison.OrdinalIgnoreCase))) return email;

        var catchAllAlias = LoadAliases(domain).FirstOrDefault(x => x.Enabled && string.Equals(x.Source, "*@" + domain, StringComparison.OrdinalIgnoreCase));
        if (catchAllAlias is not null) return catchAllAlias.Target;

        return string.IsNullOrWhiteSpace(domainInfo.CatchAll) ? email : domainInfo.CatchAll;
    }

    public bool IsLocalDomain(string domain)
    {
        EnsureDefaults();
        return GetDomain(domain) is { Enabled: true };
    }

    public string NormalizeLoginToEmail(string loginOrEmail)
    {
        var value = (loginOrEmail ?? "").Trim().ToLowerInvariant();
        return value.Contains('@') ? value : $"{NormalizeLogin(value)}@{NormalizeDomain(_options.DefaultDomain)}";
    }

    private void EnsureDefaults()
    {
        Directory.CreateDirectory(GetDomainsRoot());
        foreach (var domain in _options.LocalDomains.Append(_options.DefaultDomain).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var name = NormalizeDomain(domain);
            if (!Directory.Exists(GetDomainPath(name)))
            {
                SaveDomain(new DomainEditModel { Name = name, Enabled = true, QuotaMb = 1024 });
            }
        }

        var defaultDomain = NormalizeDomain(_options.DefaultDomain);
        var users = LoadUsers(defaultDomain).ToList();
        if (!users.Any(x => string.Equals(x.Login, "admin", StringComparison.OrdinalIgnoreCase)))
        {
            users.Add(new LocalUser { Login = "admin", Domain = defaultDomain, Password = "123456", Role = "admin", Enabled = true, QuotaMb = 1024 });
            SaveUsers(defaultDomain, users);
        }

        ImportLegacyUsers(defaultDomain);
    }

    private void ImportLegacyUsers(string defaultDomain)
    {
        var legacy = ResolvePath(_options.UsersPath);
        if (!File.Exists(legacy)) return;
        try
        {
            var data = JsonSerializer.Deserialize<UsersFile>(File.ReadAllText(legacy), JsonOptions.Default) ?? new UsersFile();
            if (data.Users.Count == 0) return;
            var grouped = data.Users.GroupBy(x => string.IsNullOrWhiteSpace(x.Domain) ? defaultDomain : NormalizeDomain(x.Domain));
            foreach (var group in grouped)
            {
                var users = LoadUsers(group.Key).ToList();
                foreach (var user in group)
                {
                    var login = NormalizeLogin(user.Login);
                    if (users.Any(x => string.Equals(x.Login, login, StringComparison.OrdinalIgnoreCase))) continue;
                    user.Login = login;
                    user.Domain = group.Key;
                    users.Add(user);
                }
                SaveUsers(group.Key, users);
            }
        }
        catch { }
    }

    private DomainInfo? LoadDomain(string domain)
    {
        var path = Path.Combine(GetDomainPath(domain), "settings.json");
        if (!File.Exists(path))
        {
            var info = new DomainInfo { Name = NormalizeDomain(domain), Enabled = true, QuotaMb = 1024 };
            SaveDomainInfo(info);
            return info;
        }
        try
        {
            var info = JsonSerializer.Deserialize<DomainInfo>(File.ReadAllText(path), JsonOptions.Default) ?? new DomainInfo();
            info.Name = NormalizeDomain(string.IsNullOrWhiteSpace(info.Name) ? domain : info.Name);
            return info;
        }
        catch { return null; }
    }

    private void SaveDomainInfo(DomainInfo info)
    {
        Directory.CreateDirectory(GetDomainPath(info.Name));
        File.WriteAllText(Path.Combine(GetDomainPath(info.Name), "settings.json"), JsonSerializer.Serialize(info, JsonOptions.Default));
    }

    private List<LocalUser> LoadUsers(string domain)
    {
        EnsureDomainFiles(domain);
        try
        {
            var file = Path.Combine(GetDomainPath(domain), "users.json");
            var data = JsonSerializer.Deserialize<UsersFile>(File.ReadAllText(file), JsonOptions.Default) ?? new UsersFile();
            foreach (var user in data.Users) user.Domain = NormalizeDomain(string.IsNullOrWhiteSpace(user.Domain) ? domain : user.Domain);
            return data.Users;
        }
        catch { return []; }
    }

    private void SaveUsers(string domain, List<LocalUser> users)
    {
        EnsureDomainFiles(domain);
        File.WriteAllText(Path.Combine(GetDomainPath(domain), "users.json"), JsonSerializer.Serialize(new UsersFile { Users = users }, JsonOptions.Default));
    }

    private List<AliasInfo> LoadAliases(string domain)
    {
        EnsureDomainFiles(domain);
        try
        {
            var file = Path.Combine(GetDomainPath(domain), "aliases.json");
            var data = JsonSerializer.Deserialize<AliasesFile>(File.ReadAllText(file), JsonOptions.Default) ?? new AliasesFile();
            return data.Aliases;
        }
        catch { return []; }
    }

    private void SaveAliases(string domain, List<AliasInfo> aliases)
    {
        EnsureDomainFiles(domain);
        File.WriteAllText(Path.Combine(GetDomainPath(domain), "aliases.json"), JsonSerializer.Serialize(new AliasesFile { Aliases = aliases }, JsonOptions.Default));
    }

    private void EnsureDomainFiles(string domain)
    {
        var path = GetDomainPath(NormalizeDomain(domain));
        Directory.CreateDirectory(path);
        var users = Path.Combine(path, "users.json");
        var aliases = Path.Combine(path, "aliases.json");
        var settings = Path.Combine(path, "settings.json");
        if (!File.Exists(users)) File.WriteAllText(users, JsonSerializer.Serialize(new UsersFile(), JsonOptions.Default));
        if (!File.Exists(aliases)) File.WriteAllText(aliases, JsonSerializer.Serialize(new AliasesFile(), JsonOptions.Default));
        if (!File.Exists(settings)) SaveDomainInfo(new DomainInfo { Name = NormalizeDomain(domain), Enabled = true, QuotaMb = 1024 });
    }

    private string GetDomainsRoot() => Path.Combine(ResolvePath(_options.StorePath), "domains");
    private string GetDomainPath(string domain) => Path.Combine(GetDomainsRoot(), SafeName(NormalizeDomain(domain)));

    private string ResolvePath(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return _contentRoot;
        return Path.IsPathRooted(value)
            ? Path.GetFullPath(value)
            : Path.GetFullPath(value, _contentRoot);
    }

    private static string NormalizeDomain(string domain) => (domain ?? "").Trim().Trim('@').ToLowerInvariant();
    private static string NormalizeLogin(string login) => (login ?? "").Trim().Split('@')[0].ToLowerInvariant();
    private static string NormalizeEmail(string email) => (email ?? "").Trim().ToLowerInvariant();

    private static (string Login, string Domain) SplitEmail(string email)
    {
        var parts = NormalizeEmail(email).Split('@', 2);
        return parts.Length == 2 ? (parts[0], parts[1]) : (parts[0], "");
    }

    private static string SafeName(string value) => new string(value.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch).ToArray()).Replace('@', '_');
}

public sealed class DomainInfo
{
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string CatchAll { get; set; } = "";
    public int QuotaMb { get; set; } = 1024;
}

public sealed class DomainEditModel
{
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string CatchAll { get; set; } = "";
    public int QuotaMb { get; set; } = 1024;
}

public sealed class UserEditModel
{
    public string Login { get; set; } = "";
    public string Domain { get; set; } = "";
    public string Password { get; set; } = "";
    public string Role { get; set; } = "user";
    public bool Enabled { get; set; } = true;
    public int QuotaMb { get; set; } = 1024;
}

public sealed class AliasInfo
{
    public string Source { get; set; } = "";
    public string Target { get; set; } = "";
    public bool Enabled { get; set; } = true;
}

public sealed class AliasEditModel
{
    public string Source { get; set; } = "";
    public string Target { get; set; } = "";
    public bool Enabled { get; set; } = true;
}

public sealed class AliasesFile
{
    public List<AliasInfo> Aliases { get; set; } = [];
}
