using Microsoft.Extensions.DependencyInjection;

namespace GH.MailServer.Web.Services.Security;

public static class SecurityExtensions
{
    public static IServiceCollection AddMailSecurity(this IServiceCollection services)
    {
        services.AddSingleton<JwtTokenService>();
        services.AddSingleton<RefreshTokenService>();
        return services;
    }
}
