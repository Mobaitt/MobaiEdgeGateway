// 业务说明：验证 WebSocket 数据订阅只允许具备数据读取权限的已认证用户建立连接。
using System.Security.Claims;
using EdgeGateway.Infrastructure.Communication.WebSocket;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EdgeGateway.Tests.Integration;

/// <summary>覆盖 WebSocket 握手入口的身份和数据读取授权边界。</summary>
public sealed class WebSocketAuthorizationTests
{
    [Fact]
    public async Task AuthenticatedControlOnlyUserCannotOpenDataSubscription()
    {
        var context = CreateRequestContext("device:write");
        var middleware = CreateMiddleware();

        await middleware.InvokeAsync(context, new WebSocketConnectionManager(NullLogger<WebSocketConnectionManager>.Instance));

        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    [Fact]
    public async Task AuthenticatedReadOnlyUserPassesAuthorizationAndReachesWebSocketProtocolCheck()
    {
        var context = CreateRequestContext("datapoint:read");
        var middleware = CreateMiddleware();

        await middleware.InvokeAsync(context, new WebSocketConnectionManager(NullLogger<WebSocketConnectionManager>.Instance));

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
    }

    private static WebSocketServerMiddleware CreateMiddleware() => new(
        _ => Task.CompletedTask,
        NullLogger<WebSocketServerMiddleware>.Instance,
        new ConfigurationBuilder().Build());

    private static DefaultHttpContext CreateRequestContext(string permission)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/ws";
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [new Claim("permission", permission)], "test"));
        return context;
    }
}
