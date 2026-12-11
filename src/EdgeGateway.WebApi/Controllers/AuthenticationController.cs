// 业务说明：本控制器负责用户登录、会话查询、注销和防跨站令牌接口。
using System.Security.Claims;
using EdgeGateway.WebApi.Contracts.Common;
using EdgeGateway.WebApi.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace EdgeGateway.WebApi.Controllers;

/// <summary>
/// 本控制器负责用户登录、会话查询、注销和防跨站令牌接口。
/// </summary>
[ApiController]
[Route("api/auth")]
public sealed class AuthenticationController(
    ILogger<AuthenticationController> logger) : ControllerBase
{
    /// <summary>
    /// 为登录及其他受保护请求生成跨站请求伪造校验令牌。
    /// </summary>
    [AllowAnonymous]
    [HttpGet("csrf")]
    public IActionResult GetCsrfToken([FromServices] Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery)
    {
        var tokens = antiforgery.GetAndStoreTokens(HttpContext);
        return Ok(new { requestToken = tokens.RequestToken });
    }

    /// <summary>
    /// 校验用户名和密码，通过后建立认证会话并返回用户权限。
    /// </summary>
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

    /// <summary>
    /// 返回当前认证会话对应的用户身份和权限。
    /// </summary>
    [Authorize]
    [HttpGet("me")]
    public IActionResult GetCurrentUser() => Ok(new AuthenticatedUserResponse(
        User.Identity?.Name ?? string.Empty,
        User.FindAll(GatewayPermissions.PermissionClaim).Select(claim => claim.Value).Distinct().ToArray()));

    /// <summary>
    /// 注销当前认证会话并清理相关身份凭据。
    /// </summary>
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
