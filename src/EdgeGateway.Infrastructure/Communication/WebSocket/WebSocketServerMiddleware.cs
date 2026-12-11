// 业务说明：本通信适配模块负责WebSocket 实时数据连接与发送的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using EdgeGateway.Domain.Channels;
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using Microsoft.AspNetCore.Authentication;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace EdgeGateway.Infrastructure.Communication.WebSocket;

/// <summary>
/// WebSocket 服务端中间件 - 处理 WebSocket 连接请求
/// </summary>
public class WebSocketServerMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<WebSocketServerMiddleware> _logger;
    private readonly string _path;
    private readonly HashSet<string> _allowedOrigins;
    private const int MaxClientMessageBytes = 64 * 1024;
    private const int MaxActiveClients = 128;

    public WebSocketServerMiddleware(
        RequestDelegate next,
        ILogger<WebSocketServerMiddleware> logger,
        IConfiguration configuration)
    {
        _next = next;
        _logger = logger;
        _path = "/ws";
        _allowedOrigins = configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()?
            .Select(NormalizeOrigin)
            .Where(origin => origin != null)
            .Select(origin => origin!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    public async Task InvokeAsync(HttpContext context, WebSocketConnectionManager connectionManager)
    {
        // 记录所有请求，方便调试
        _logger.LogDebug("收到请求：{Method} {Path}", context.Request.Method, context.Request.Path);

        // 只处理 WebSocket 路径
        if (context.Request.Path == _path)
        {
            if (context.User.Identity?.IsAuthenticated != true)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            // 订阅实时设备数据需要只读权限；仅登录但没有数据读取授权的用户不能建立数据通道。
            if (!HasDataReadPermission(context))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            if (connectionManager.Count >= MaxActiveClients)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }

            // 记录请求头信息，帮助调试
            _logger.LogInformation(
                "收到 /ws 请求\n" +
                "  Method: {Method}\n" +
                "  IsWebSocketRequest: {IsWebSocket}\n" +
                "  Headers: {Headers}",
                context.Request.Method,
                context.WebSockets.IsWebSocketRequest,
                $"{context.Request.Headers.Count} headers received");

            if (context.WebSockets.IsWebSocketRequest)
            {
                if (!IsAllowedBrowserOrigin(context))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }

                var sessionExpiresAt = context.Features.Get<IAuthenticateResultFeature>()?
                    .AuthenticateResult?.Properties?.ExpiresUtc;
                await HandleWebSocketRequestAsync(context, connectionManager, sessionExpiresAt);
                return;
            }
            else
            {
                _logger.LogWarning(
                    "请求路径匹配但不是 WebSocket 请求\n" +
                    "  可能原因：\n" +
                    "  1. 缺少 Connection: Upgrade 头\n" +
                    "  2. 缺少 Upgrade: websocket 头\n" +
                    "  3. 使用了错误的协议（HTTP 而不是 WebSocket）");

                // 返回错误提示
                context.Response.StatusCode = 400;
                context.Response.ContentType = "application/json";
                var error = JsonSerializer.Serialize(new
                {
                    error = "Bad Request",
                    message = "This endpoint requires a WebSocket connection",
                    hint = "Please use ws:// or wss:// protocol instead of http://"
                });
                await context.Response.WriteAsync(error);
                return;
            }
        }

        await _next(context);
    }

    private static bool HasDataReadPermission(HttpContext context) =>
        context.User.HasClaim("permission", "device:read") ||
        context.User.HasClaim("permission", "datapoint:read") ||
        context.User.HasClaim("permission", "system:admin");

    private bool IsAllowedBrowserOrigin(HttpContext context)
    {
        if (!context.Request.Headers.TryGetValue("Origin", out var values) || values.Count == 0)
            return true; // Native clients may omit Origin; authentication remains a separate control.

        if (values.Count != 1)
            return false;

        var origin = NormalizeOrigin(values[0]);
        if (origin == null)
            return false;

        var requestOrigin = NormalizeOrigin($"{context.Request.Scheme}://{context.Request.Host}");
        return string.Equals(origin, requestOrigin, StringComparison.OrdinalIgnoreCase) || _allowedOrigins.Contains(origin);
    }

    private static string? NormalizeOrigin(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrEmpty(uri.Host))
        {
            return null;
        }

        return uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
    }

    private async Task HandleWebSocketRequestAsync(
        HttpContext context,
        WebSocketConnectionManager connectionManager,
        DateTimeOffset? sessionExpiresAt)
    {
        var clientId = Guid.NewGuid().ToString("N")[..8];
        System.Net.WebSockets.WebSocket? webSocket = null;
        WebSocketClient? client = null;

        try
        {
            // 获取订阅主题（从 Query 或 Header）
            string? subscribeTopic = null;
            if (context.Request.Headers.TryGetValue("X-Subscribe-Topic", out var topicHeader))
            {
                subscribeTopic = topicHeader.ToString();
            }
            else if (context.Request.Query.TryGetValue("topic", out var topicQuery))
            {
                subscribeTopic = topicQuery.ToString();
            }

            // 验证订阅主题是否对应已启用的 WebSocket 通道
            if (!string.IsNullOrEmpty(subscribeTopic))
            {
                var isValidTopic = await ValidateSubscribeTopicAsync(context, subscribeTopic);
                if (!isValidTopic)
                {
                    _logger.LogWarning("客户端连接被拒绝：订阅主题 {Topic} 未配置或通道未启用", subscribeTopic);

                    // 返回错误提示
                    context.Response.StatusCode = 403;
                    context.Response.ContentType = "application/json";
                    var error = JsonSerializer.Serialize(new
                    {
                        error = "Forbidden",
                        message = $"订阅主题 '{subscribeTopic}' 未配置或通道未启用",
                        hint = "请确保已创建 WebSocket 类型的发送通道并启用，且订阅主题匹配"
                    });
                    await context.Response.WriteAsync(error);
                    return;
                }
            }

            // 接受 WebSocket 连接
            webSocket = await context.WebSockets.AcceptWebSocketAsync();

            // 创建客户端包装对象
            client = new WebSocketClient(webSocket, clientId, _logger);
            if (!string.IsNullOrEmpty(subscribeTopic))
            {
                client.SetSubscribeTopic(subscribeTopic);
            }

            // 添加到连接管理器
            if (!connectionManager.TryAddClient(clientId, client, MaxActiveClients))
            {
                client = null;
                await webSocket.CloseOutputAsync(
                    WebSocketCloseStatus.EndpointUnavailable,
                    "WebSocket server is at capacity.",
                    context.RequestAborted);
                return;
            }

            // 启动接收循环，处理客户端消息
            await ReceiveLoopAsync(client, connectionManager, _logger, context, sessionExpiresAt);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "WebSocket 连接异常：{ClientId}", clientId);
        }
        finally
        {
            // 清理连接
            if (client != null)
            {
                await connectionManager.RemoveClientAsync(clientId);
            }
            else if (webSocket != null)
            {
                webSocket.Dispose();
            }
        }
    }

    /// <summary>
    /// 验证订阅主题是否对应已启用的 WebSocket 通道
    /// </summary>
    private async Task<bool> ValidateSubscribeTopicAsync(HttpContext context, string subscribeTopic)
    {
        try
        {
            // 从服务容器获取数据库上下文
            using var scope = context.RequestServices.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<GatewayDbContext>();

            // 获取所有 WebSocket 通道到内存中进行比较（避免 EF Core 翻译问题）
            var channels = await dbContext.Channels
                .Where(c => c.IsEnabled && c.Protocol == SendProtocol.WebSocket)
                .ToListAsync();

            // 在内存中检查是否存在匹配的通道
            var isValid = channels.Any(c =>
                !string.IsNullOrEmpty(c.WsSubscribeTopic) &&
                string.Equals(c.WsSubscribeTopic, subscribeTopic, StringComparison.OrdinalIgnoreCase)
            );

            if (!isValid)
            {
                _logger.LogWarning(
                    "订阅主题验证失败：{Topic}\n可用通道：{Channels}",
                    subscribeTopic,
                    string.Join(", ", channels.Select(c => $"{c.Name}(主题：{c.WsSubscribeTopic ?? "未配置"})")));
            }

            return isValid;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "验证订阅主题时出错：{Topic}", subscribeTopic);
            return false;
        }
    }

    /// <summary>
    /// 接收循环 - 处理客户端发送的消息
    /// </summary>
    private async Task ReceiveLoopAsync(
        WebSocketClient client,
        WebSocketConnectionManager connectionManager,
        ILogger logger,
        HttpContext context,
        DateTimeOffset? sessionExpiresAt)
    {
        var buffer = new byte[4096];
        using var messageBuffer = new MemoryStream();
        using var receiveCancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        if (sessionExpiresAt is { } expiresAt)
        {
            var remainingSession = expiresAt - DateTimeOffset.UtcNow;
            receiveCancellation.CancelAfter(remainingSession > TimeSpan.Zero ? remainingSession : TimeSpan.Zero);
        }

        try
        {
            while (client.WebSocket.State == WebSocketState.Open)
            {
                var result = await client.WebSocket.ReceiveAsync(
                    new ArraySegment<byte>(buffer),
                    receiveCancellation.Token);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    logger.LogInformation("客户端 {ClientId} 发送关闭请求", client.ClientId);
                    break;
                }
                if (result.MessageType != WebSocketMessageType.Text)
                {
                    await client.WebSocket.CloseOutputAsync(WebSocketCloseStatus.InvalidMessageType, "Text frames are required.", context.RequestAborted);
                    break;
                }
                if (messageBuffer.Length + result.Count > MaxClientMessageBytes)
                {
                    await client.WebSocket.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, "Client message exceeds the configured limit.", context.RequestAborted);
                    break;
                }
                if (result.Count > 0)
                    await messageBuffer.WriteAsync(buffer.AsMemory(0, result.Count), context.RequestAborted);
                if (result.EndOfMessage)
                {
                    var message = Encoding.UTF8.GetString(messageBuffer.ToArray());
                    messageBuffer.SetLength(0);
                    await HandleClientMessageAsync(client, message, connectionManager, logger, context);
                }
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            logger.LogInformation("客户端 {ClientId} 请求已取消，连接关闭", client.ClientId);
        }
        catch (OperationCanceledException) when (sessionExpiresAt is { } expiredAt && DateTimeOffset.UtcNow >= expiredAt)
        {
            logger.LogInformation("客户端 {ClientId} 的认证会话已过期，关闭 WebSocket 连接", client.ClientId);
            if (client.WebSocket.State == WebSocketState.Open)
            {
                try
                {
                    await client.WebSocket.CloseOutputAsync(
                        WebSocketCloseStatus.PolicyViolation,
                        "Authentication session expired.",
                        CancellationToken.None);
                }
                catch (WebSocketException exception)
                {
                    logger.LogDebug(exception, "认证过期时 WebSocket 已无法发送关闭帧：{ClientId}", client.ClientId);
                }
            }
        }
        catch (WebSocketException ex) when (ex.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely)
        {
            logger.LogInformation("客户端 {ClientId} 连接意外关闭", client.ClientId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "客户端 {ClientId} 接收消息异常", client.ClientId);
        }
    }

    /// <summary>
    /// 处理客户端消息
    /// </summary>
    private async Task HandleClientMessageAsync(WebSocketClient client, string message, WebSocketConnectionManager connectionManager, ILogger logger, HttpContext context)
    {
        try
        {
            logger.LogDebug("收到 WebSocket 客户端 {ClientId} 的订阅控制消息", client.ClientId);

            using var doc = JsonDocument.Parse(message);
            var root = doc.RootElement;

            if (root.TryGetProperty("type", out var typeProp))
            {
                var messageType = typeProp.GetString()?.ToLower();

                switch (messageType)
                {
                    case "ping":
                        // 响应心跳
                        var pong = new { type = "pong", timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
                        await client.SendAsync(JsonSerializer.Serialize(pong));
                        break;

                    case "subscribe":
                        // 客户端订阅主题
                        if (root.TryGetProperty("topic", out var topicProp))
                        {
                            var topic = topicProp.GetString();
                            if (!string.IsNullOrEmpty(topic))
                            {
                                if (!await ValidateSubscribeTopicAsync(context, topic))
                                {
                                    await client.SendAsync(JsonSerializer.Serialize(new { type = "error", message = "Topic is not configured or enabled" }));
                                    break;
                                }
                                client.SetSubscribeTopic(topic);
                                var ack = new { type = "ack", action = "subscribe", topic };
                                await client.SendAsync(JsonSerializer.Serialize(ack));
                            }
                        }

                        break;

                    case "unsubscribe":
                        // 客户端取消订阅
                        client.SetSubscribeTopic(string.Empty);
                        var unsubAck = new { type = "ack", action = "unsubscribe" };
                        await client.SendAsync(JsonSerializer.Serialize(unsubAck));
                        break;

                    case "data":
                        // 客户端上报数据（如果需要处理）
                        logger.LogInformation("客户端 {ClientId} 上报数据", client.ClientId);
                        break;

                    default:
                        logger.LogWarning("未知消息类型：{Type}", messageType);
                        break;
                }
            }
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "解析 WebSocket 客户端 {ClientId} 消息失败", client.ClientId);
        }
    }
}

/// <summary>
/// WebSocket 中间件扩展方法
/// </summary>
public static class WebSocketServerMiddlewareExtensions
{
    public static IApplicationBuilder UseWebSocketServer(this IApplicationBuilder builder)
    {
        return builder.UseMiddleware<WebSocketServerMiddleware>();
    }
}
