// 业务说明：根据 HTTP 服务端通道的访问配置，提供最新遥测快照。
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace EdgeGateway.Infrastructure.Communication.Http;

/// <summary>HTTP 服务端数据缓存。注册、更新、注销互斥，响应写入在锁外进行。</summary>
public class HttpListenerService : IHttpListenerService, IDisposable
{
    private readonly ILogger<HttpListenerService> _logger;
    private readonly Dictionary<string, Endpoint> _endpoints = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _syncRoot = new();
    private bool _disposed;

    public HttpListenerService(ILogger<HttpListenerService> logger) => _logger = logger;

    public void RegisterEndpoint(string path, object owner, bool allowAnonymous)
    {
        lock (_syncRoot)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_endpoints.TryGetValue(path, out var endpoint) && !ReferenceEquals(endpoint.Owner, owner))
                throw new InvalidOperationException($"HTTP 服务端路径已被其他通道占用：{path}");

            _endpoints[path] = new Endpoint(owner, allowAnonymous);
        }
        _logger.LogInformation("HTTP 服务端点已注册：{Path}", path);
    }

    public void UpdateData(string path, object owner, string jsonData)
    {
        lock (_syncRoot)
        {
            // 注销后的迟到更新不能重新创建端点。
            if (_endpoints.TryGetValue(path, out var endpoint) && ReferenceEquals(endpoint.Owner, owner))
                _endpoints[path] = endpoint with { JsonData = jsonData };
        }
    }

    public Task StopAsync(string path, object owner)
    {
        lock (_syncRoot)
        {
            if (!_endpoints.TryGetValue(path, out var endpoint) || !ReferenceEquals(endpoint.Owner, owner))
                return Task.CompletedTask;
            _endpoints.Remove(path);
        }
        _logger.LogInformation("HTTP 服务端点已注销：{Path}", path);
        return Task.CompletedTask;
    }

    public async Task HandleRequestAsync(HttpContext context, Func<bool> validateApiKey)
    {
        context.Response.Headers.CacheControl = "no-store";
        var path = context.Request.Path.Value ?? "/";
        Endpoint? endpoint;
        lock (_syncRoot) { _endpoints.TryGetValue(path, out endpoint); }

        var isGet = HttpMethods.IsGet(context.Request.Method);
        if (!(isGet && endpoint is { AllowAnonymous: true }) && !validateApiKey())
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (!isGet)
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            context.Response.Headers.Allow = "GET";
            await context.Response.WriteAsync($"Method Not Allowed: {context.Request.Method}", context.RequestAborted);
            return;
        }

        if (endpoint is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await context.Response.WriteAsync("Not Found", context.RequestAborted);
            return;
        }

        context.Response.ContentType = "application/json";
        context.Response.Headers.CacheControl = "no-store";
        var jsonData = endpoint.JsonData;
        context.Response.StatusCode = jsonData == null ? StatusCodes.Status404NotFound : StatusCodes.Status200OK;
        await context.Response.WriteAsync(jsonData ?? JsonSerializer.Serialize(new
        {
            error = "No data available yet", path, timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        }), context.RequestAborted);
    }

    public void Dispose()
    {
        lock (_syncRoot)
        {
            _disposed = true;
            _endpoints.Clear();
        }
    }

    private sealed record Endpoint(object Owner, bool AllowAnonymous, string? JsonData = null);
}
