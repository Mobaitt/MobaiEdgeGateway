// 业务说明：验证 WebSocket 数据订阅只允许具备数据读取权限的已认证用户建立连接。
using System.Security.Claims;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http.Features;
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

    /// <summary>浏览器携带未配置的跨站 Origin 时，必须在接受 WebSocket 握手前拒绝。</summary>
    [Fact]
    public async Task AuthenticatedReadOnlyUserWithForeignOriginIsRejectedBeforeHandshake()
    {
        var context = CreateRequestContext("datapoint:read");
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("gateway.example.local");
        context.Request.Headers.Origin = "https://untrusted.example";
        var socketFeature = new TestWebSocketFeature(new WaitingWebSocket());
        context.Features.Set<IHttpWebSocketFeature>(socketFeature);

        await CreateMiddleware().InvokeAsync(
            context,
            new WebSocketConnectionManager(NullLogger<WebSocketConnectionManager>.Instance));

        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
        Assert.False(socketFeature.AcceptCalled);
    }

    [Fact]
    public async Task WebSocketSessionClosesWhenCookieTicketExpires()
    {
        var context = CreateRequestContext("datapoint:read");
        var socket = new WaitingWebSocket();
        var expiresAt = DateTimeOffset.UtcNow.AddMilliseconds(150);
        context.Features.Set<IHttpWebSocketFeature>(new TestWebSocketFeature(socket));
        context.Features.Set<IAuthenticateResultFeature>(new TestAuthenticateResultFeature
        {
            AuthenticateResult = AuthenticateResult.Success(new AuthenticationTicket(
                context.User,
                new AuthenticationProperties { ExpiresUtc = expiresAt },
                "test"))
        });

        await CreateMiddleware().InvokeAsync(
            context,
            new WebSocketConnectionManager(NullLogger<WebSocketConnectionManager>.Instance))
            .WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(WebSocketCloseStatus.PolicyViolation, socket.CloseStatus);
        Assert.Equal("Authentication session expired.", socket.CloseStatusDescription);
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

    private sealed class TestAuthenticateResultFeature : IAuthenticateResultFeature
    {
        public AuthenticateResult? AuthenticateResult { get; set; }
    }

    private sealed class TestWebSocketFeature(WaitingWebSocket socket) : IHttpWebSocketFeature
    {
        public bool IsWebSocketRequest => true;
        public bool AcceptCalled { get; private set; }
        public Task<WebSocket> AcceptAsync(WebSocketAcceptContext context)
        {
            AcceptCalled = true;
            return Task.FromResult<WebSocket>(socket);
        }
    }

    private sealed class WaitingWebSocket : WebSocket
    {
        private WebSocketState _state = WebSocketState.Open;
        private WebSocketCloseStatus? _closeStatus;
        private string? _closeStatusDescription;
        public override WebSocketCloseStatus? CloseStatus => _closeStatus;
        public override string? CloseStatusDescription => _closeStatusDescription;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;
        public override void Abort() => _state = WebSocketState.Aborted;
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _closeStatus = closeStatus;
            _closeStatusDescription = statusDescription;
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _closeStatus = closeStatus;
            _closeStatusDescription = statusDescription;
            _state = WebSocketState.CloseSent;
            return Task.CompletedTask;
        }
        public override void Dispose() => _state = WebSocketState.Closed;
        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new WebSocketReceiveResult(0, WebSocketMessageType.Text, false);
        }
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
