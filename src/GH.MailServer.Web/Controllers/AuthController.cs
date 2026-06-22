
using Microsoft.AspNetCore.Mvc;
using GH.MailServer.Web.Services.Security;

namespace GH.MailServer.Web.Controllers;

[ApiController]
[Route("api/auth")]
public class AuthController : ControllerBase
{
    private readonly JwtTokenService _jwt;
    private readonly RefreshTokenService _refresh;

    public AuthController(JwtTokenService jwt, RefreshTokenService refresh)
    {
        _jwt = jwt;
        _refresh = refresh;
    }

    [HttpPost("login")]
    public IActionResult Login(string user, string password)
    {
        var role = user.Contains("admin") ? Roles.Admin : Roles.User;

        var access = _jwt.GenerateToken(user, role);
        var refresh = _refresh.Issue(user);

        return Ok(new { access, refresh, role });
    }

    [HttpPost("refresh")]
    public IActionResult Refresh(string refreshToken)
    {
        if(!_refresh.Validate(refreshToken, out var user))
            return Unauthorized();

        var role = user.Contains("admin") ? Roles.Admin : Roles.User;
        var access = _jwt.GenerateToken(user, role);

        return Ok(new { access });
    }
}
