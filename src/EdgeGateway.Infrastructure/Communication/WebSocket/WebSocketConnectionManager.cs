// 业务说明：连接管理器负责 WebSocket 客户端登记、主题广播和有界关闭，任何通道策略都不能擅自拥有客户端连接。
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace EdgeGateway.Infrastructure.Communication.WebSocket;

/// <summary>单个 WebSocket 客户端的真实发送结果。</summary>
public enum SocketSendStatus
{
    Sent,
    Closed,
    TimedOut,
    Failed
}

/// <summary>记录指定客户端一次 WebSocket 写入是否真正完成。</summary>
public sealed record SocketSendResult(string ClientId, SocketSendStatus Status, string? Error = null);

/// <summary>汇总一次主题广播请求数、实际写入成功数和失败数。</summary>
public sealed record BroadcastResult(int RequestedCount, int SuccessCount, int FailedCount);

/// <summary>集中管理网关中的 WebSocket 客户端，确保广播状态来自真实 Socket 写入结果。</summary>
public class WebSocketConnectionManager
{
    private static readonly TimeSpan ClientCloseWait = TimeSpan.FromSeconds(6);
    private readonly ConcurrentDictionary<string, WebSocketClient> _clients = new();
    private readonly ConcurrentDictionary<WebSocketClient, Task> _closingClients = new();
    private readonly ILogger<WebSocketConnectionManager> _logger;
    private readonly object _admissionLock = new();

    public WebSocketConnectionManager(ILogger<WebSocketConnectionManager> logger)
    {
        _logger = logger;
    }

    /// <summary>在并发上限内登记一个新连接。</summary>
    public bool TryAddClient(string clientId, WebSocketClient client, int maximumClients)
    {
        lock (_admissionLock)
        {
            if (_clients.Count >= maximumClients || !_clients.TryAdd(clientId, client))
                return false;
        }

        _logger.LogInformation("客户端已连接：{ClientId}，当前在线：{Count}", clientId, _clients.Count);
        return true;
    }

    /// <summary>按连接 ID 移除当前客户端；迟到清理只会移除原连接实例。</summary>
    public async Task RemoveClientAsync(string clientId)
    {
        if (!_clients.TryGetValue(clientId, out var client))
            return;

        await RemoveClientAsync(clientId, client).ConfigureAwait(false);
    }

    /// <summary>移除指定连接实例，避免旧连接清理删除同 ID 的新连接。</summary>
    public async Task RemoveClientAsync(string clientId, WebSocketClient expectedClient)
    {
        lock (_admissionLock)
        {
            if (!_clients.TryRemove(new KeyValuePair<string, WebSocketClient>(clientId, expectedClient)))
                return;
        }

        await CloseClientWithinBudgetAsync(expectedClient).ConfigureAwait(false);
        _logger.LogInformation("客户端已断开：{ClientId}，当前在线：{Count}", clientId, _clients.Count);
    }

    /// <summary>返回当前连接 ID 快照。</summary>
    public IEnumerable<string> GetAllClientIds() => _clients.Keys.ToArray();

    /// <summary>按连接 ID 查找客户端。</summary>
    public WebSocketClient? GetClient(string clientId) => _clients.TryGetValue(clientId, out var client) ? client : null;

    /// <summary>返回订阅了指定主题的当前客户端快照。</summary>
    public IEnumerable<WebSocketClient> GetClientsByTopic(string topic) =>
        _clients.Values.Where(client => string.Equals(client.SubscribeTopic, topic, StringComparison.OrdinalIgnoreCase)).ToArray();

    /// <summary>向当前连接广播，返回实际成功和失败数。</summary>
    public async Task<BroadcastResult> BroadcastAsync(string message, CancellationToken cancellationToken = default)
    {
        var clients = _clients.Values.ToArray();
        return await BroadcastAsync(clients, message, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>仅向订阅指定主题的客户端广播，并按实际 Socket 写入结果统计。</summary>
    public Task<BroadcastResult> BroadcastToTopicAsync(string topic, string message, CancellationToken cancellationToken = default) =>
        BroadcastAsync(GetClientsByTopic(topic).ToArray(), message, cancellationToken);

    private async Task<BroadcastResult> BroadcastAsync(
        IReadOnlyList<WebSocketClient> clients,
        string message,
        CancellationToken cancellationToken)
    {
        if (clients.Count == 0)
            return new BroadcastResult(0, 0, 0);

        var results = await Task.WhenAll(clients.Select(client => client.TrySendAsync(message, cancellationToken)))
            .ConfigureAwait(false);
        var succeeded = results.Count(result => result.Status == SocketSendStatus.Sent);
        var failed = results.Count(result => result.Status != SocketSendStatus.Sent);

        foreach (var result in results.Where(result => result.Status is SocketSendStatus.TimedOut or SocketSendStatus.Failed))
        {
            if (_clients.TryGetValue(result.ClientId, out var client))
                await RemoveClientAsync(result.ClientId, client).ConfigureAwait(false);
        }

        return new BroadcastResult(results.Length, succeeded, failed);
    }

    /// <summary>向指定客户端写入消息；写入异常会通过兼容包装方法传递给调用方。</summary>
    public async Task SendToClientAsync(string clientId, string message)
    {
        if (GetClient(clientId) is { } client)
            await client.SendAsync(message).ConfigureAwait(false);
    }

    /// <summary>返回当前已登记的客户端数量。</summary>
    public int Count => _clients.Count;

    /// <summary>显式管理操作：关闭指定主题的连接；通道策略释放不能调用此方法。</summary>
    public Task CloseTopicAsync(string topic) => CloseClientsAsync(GetClientsByTopic(topic).ToArray());

    /// <summary>关闭当前所有客户端；超过等待预算的客户端仍保留在关闭任务表中。</summary>
    public async Task CloseAllAsync()
    {
        var clients = _clients.Values.ToArray();
        await CloseClientsAsync(clients).ConfigureAwait(false);
        _logger.LogInformation("WebSocket 客户端关闭已请求；当前在线：{Count}，待释放：{ClosingCount}", _clients.Count, _closingClients.Count);
    }

    private async Task CloseClientsAsync(IReadOnlyList<WebSocketClient> clients)
    {
        var closeTasks = new List<Task>(clients.Count);
        foreach (var client in clients)
        {
            lock (_admissionLock)
                _clients.TryRemove(new KeyValuePair<string, WebSocketClient>(client.ClientId, client));
            closeTasks.Add(CloseClientWithinBudgetAsync(client));
        }

        await Task.WhenAll(closeTasks).ConfigureAwait(false);
    }

    private async Task CloseClientWithinBudgetAsync(WebSocketClient client)
    {
        var trackedClose = TrackClientClose(client);
        try
        {
            await trackedClose.WaitAsync(ClientCloseWait).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // 超时只结束本次等待；连接对象和实际关闭任务继续由管理器持有。
            _logger.LogWarning("WebSocket 客户端 {ClientId} 仍在关闭；资源保持跟踪，待发送操作退出后再释放", client.ClientId);
        }
    }

    private Task TrackClientClose(WebSocketClient client)
    {
        if (_closingClients.TryGetValue(client, out var existing))
            return existing;

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_closingClients.TryAdd(client, completion.Task))
            return _closingClients[client];

        _ = CompleteTrackedCloseAsync(client, completion);
        return completion.Task;
    }

    private async Task CompleteTrackedCloseAsync(WebSocketClient client, TaskCompletionSource completion)
    {
        try
        {
            await client.CloseAsync().ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "WebSocket 客户端 {ClientId} 关闭失败；资源仍由客户端对象跟踪", client.ClientId);
            completion.TrySetException(exception);
        }
        finally
        {
            _closingClients.TryRemove(new KeyValuePair<WebSocketClient, Task>(client, completion.Task));
        }
    }
}

/// <summary>拥有单个 WebSocket Socket，并串行执行该连接上的所有写操作。</summary>
public class WebSocketClient
{
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);
    private readonly System.Net.WebSockets.WebSocket _webSocket;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _closingCancellation = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly object _lifecycleLock = new();
    private readonly object _closeTaskLock = new();
    private int _lifecycleState;
    private int _activeSendCalls;
    private TaskCompletionSource? _sendCallsDrained;
    private Task? _closeTask;

    public System.Net.WebSockets.WebSocket WebSocket => _webSocket;
    public string ClientId { get; }
    public string? SubscribeTopic { get; private set; }
    public DateTime ConnectedAt { get; } = DateTime.UtcNow;

    public WebSocketClient(System.Net.WebSockets.WebSocket webSocket, string clientId, ILogger logger)
    {
        _webSocket = webSocket;
        ClientId = clientId;
        _logger = logger;
    }

    /// <summary>绑定该连接允许接收的主题。</summary>
    public void SetSubscribeTopic(string topic)
    {
        lock (_lifecycleLock)
        {
            if (_lifecycleState != 0)
                throw new InvalidOperationException("WebSocket 连接正在关闭，不能再设置订阅主题。");
            SubscribeTopic = topic;
        }

        _logger.LogDebug("客户端 {ClientId} 订阅主题：{Topic}", ClientId, topic);
    }

    /// <summary>以结构化结果报告真实 Socket 写入；所有主题广播、心跳、命令和配置发送共用同一发送锁。</summary>
    public async Task<SocketSendResult> TrySendAsync(string message, CancellationToken cancellationToken = default)
    {
        if (!TryEnterSend())
            return new SocketSendResult(ClientId, SocketSendStatus.Closed, "连接正在关闭");

        var acquired = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closingCancellation.Token);
            timeout.CancelAfter(SendTimeout);
            await _sendLock.WaitAsync(timeout.Token).ConfigureAwait(false);
            acquired = true;

            if (IsClosing || _webSocket.State != WebSocketState.Open)
                return new SocketSendResult(ClientId, SocketSendStatus.Closed, "连接已关闭");

            var bytes = Encoding.UTF8.GetBytes(message);
            await _webSocket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, timeout.Token)
                .ConfigureAwait(false);
            return new SocketSendResult(ClientId, SocketSendStatus.Sent);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (_closingCancellation.IsCancellationRequested)
        {
            return new SocketSendResult(ClientId, SocketSendStatus.Closed, "连接正在关闭");
        }
        catch (OperationCanceledException)
        {
            AbortForFailure();
            _logger.LogWarning("向客户端 {ClientId} 写入消息超时", ClientId);
            return new SocketSendResult(ClientId, SocketSendStatus.TimedOut, "Socket 写入超过 5 秒");
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "向客户端 {ClientId} 写入消息失败", ClientId);
            return new SocketSendResult(ClientId, SocketSendStatus.Failed, exception.GetType().Name);
        }
        finally
        {
            if (acquired)
                _sendLock.Release();
            ExitSend();
        }
    }

    /// <summary>兼容旧调用方；已关闭的客户端保持原有静默行为，真实失败则向调用方报告。</summary>
    public async Task SendAsync(string message, CancellationToken cancellationToken = default)
    {
        var result = await TrySendAsync(message, cancellationToken).ConfigureAwait(false);
        if (result.Status == SocketSendStatus.TimedOut)
            throw new TimeoutException(result.Error);
        if (result.Status == SocketSendStatus.Failed)
            throw new WebSocketException(result.Error);
    }

    /// <summary>向客户端发送心跳；该消息与其他协议写入共享同一串行发送通道。</summary>
    public Task SendPingAsync()
    {
        var json = JsonSerializer.Serialize(new { type = "ping", timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
        return SendAsync(json);
    }

    /// <summary>向客户端发送业务命令。</summary>
    public Task SendCommandAsync(string command, object? data = null)
    {
        object message = data is null
            ? new { type = "command", command }
            : new { type = "command", command, data };
        return SendAsync(JsonSerializer.Serialize(message));
    }

    /// <summary>向客户端发送配置更新。</summary>
    public Task SendConfigAsync(object config) => SendAsync(JsonSerializer.Serialize(new { type = "config", data = config }));

    /// <summary>共享幂等关闭任务；等待实际写操作退出后再释放 Socket、取消源和发送锁。</summary>
    public Task CloseAsync()
    {
        lock (_closeTaskLock)
            return _closeTask ??= CloseCoreAsync();
    }

    private async Task CloseCoreAsync()
    {
        lock (_lifecycleLock)
            _lifecycleState = 1;
        _closingCancellation.Cancel();

        var acquired = false;
        try
        {
            using var timeout = new CancellationTokenSource(CloseTimeout);
            try
            {
                await _sendLock.WaitAsync(timeout.Token).ConfigureAwait(false);
                acquired = true;
            }
            catch (OperationCanceledException)
            {
                // 主动终止迟迟不退出的写操作，再等待它释放共享 Socket 锁后才能安全释放资源。
                _webSocket.Abort();
                await _sendLock.WaitAsync().ConfigureAwait(false);
                acquired = true;
            }

            using var handshakeTimeout = new CancellationTokenSource(CloseTimeout);
            if (_webSocket.State == WebSocketState.Open)
            {
                try
                {
                    await _webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", handshakeTimeout.Token)
                        .ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    _logger.LogDebug(exception, "客户端 {ClientId} 未完成 WebSocket 正常握手，改为终止 Socket", ClientId);
                    _webSocket.Abort();
                }
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "关闭客户端 {ClientId} 时终止 Socket", ClientId);
            _webSocket.Abort();
        }
        finally
        {
            if (acquired)
                _sendLock.Release();

            await GetSendCallsDrainedTask().ConfigureAwait(false);
            _webSocket.Dispose();
            _closingCancellation.Dispose();
            _sendLock.Dispose();
            lock (_lifecycleLock)
                _lifecycleState = 2;
        }
    }

    private bool TryEnterSend()
    {
        lock (_lifecycleLock)
        {
            if (_lifecycleState != 0)
                return false;
            _activeSendCalls++;
            return true;
        }
    }

    private void ExitSend()
    {
        lock (_lifecycleLock)
        {
            _activeSendCalls--;
            if (_activeSendCalls == 0)
                _sendCallsDrained?.TrySetResult();
        }
    }

    private Task GetSendCallsDrainedTask()
    {
        lock (_lifecycleLock)
        {
            if (_activeSendCalls == 0)
                return Task.CompletedTask;
            return (_sendCallsDrained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    private bool IsClosing
    {
        get
        {
            lock (_lifecycleLock)
                return _lifecycleState != 0;
        }
    }

    private void AbortForFailure()
    {
        lock (_lifecycleLock)
        {
            if (_lifecycleState != 0)
                return;
            _lifecycleState = 1;
        }
        _closingCancellation.Cancel();
        _webSocket.Abort();
    }
}
