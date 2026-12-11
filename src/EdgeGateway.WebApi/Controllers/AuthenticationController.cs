using System.Security.Claims;
using EdgeGateway.WebApi.Contracts.Common;
using EdgeGateway.WebApi.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace EdgeGateway.WebApi.Controllers;

[ApiController]
[Route("api/auth")]
public sealed class AuthenticationController(
    ILogger<AuthenticationController> logger) : ControllerBase
{
    [AllowAnonymous]
    [HttpGet("csrf")]
    public IActionResult GetCsrfToken([FromServices] Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery)
    {
        var tokens = antiforgery.GetAndStoreTokens(HttpContext);
        return Ok(new { requestToken = tokens.RequestToken });
    }

    [AllowAnonymous]
    [EnableRateLimiting("auth-login")]
    [HttpPost("login")]
    public async Task<IActionResult> Login(
        [FromBody] LoginRequest request,
        [FromServices] GatewayCredentialStore credentials)
    {
        if (!credentials.TryAuthenticate(request.Username, request.Password, out var user) || user == null)
        {
            logger.LogWarning("Rejected gateway login attempt from {RemoteIp}", HttpContext.Connection.RemoteIpAddress);
            return Unauthorized(ApiResponse.Fail("用户名或密码错误"));
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Username),
            new(ClaimTypes.Name, user.Username)
        };
        claims.AddRange(user.Permissions.Select(permission => new Claim(GatewayPermissions.PermissionClaim, permission)));

        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        await HttpContext.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(identity),
            new AuthenticationProperties { IsPersistent = false, AllowRefresh = true });

        logger.LogInformation("Gateway login succeeded for {Username} from {RemoteIp}",
            user.Username, HttpContext.Connection.RemoteIpAddress);
        return Ok(new AuthenticatedUserResponse(user.Username, user.Permissions));
    }

    [Authorize]
    [HttpGet("me")]
    public IActionResult GetCurrentUser() => Ok(new AuthenticatedUserResponse(
        User.Identity?.Name ?? string.Empty,
        User.FindAll(GatewayPermissions.PermissionClaim).Select(claim => claim.Value).Distinct().ToArray()));

    [Authorize]
    [HttpPost("logout")]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return Ok(ApiResponse.Ok("已退出登录"));
    }

    public sealed class LoginRequest
    {
        public string Username { get; init; } = string.Empty;
        public string Password { get; init; } = string.Empty;
    }

    public sealed record AuthenticatedUserResponse(string Username, IReadOnlyList<string> Permissions);
}
