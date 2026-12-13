// 业务说明：本通信适配模块负责WebSocket 实时数据连接与发送的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using EdgeGateway.Application.Abstractions.Sending;
using EdgeGateway.Application.Sending.Models;
using EdgeGateway.Domain.Channels;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace EdgeGateway.Infrastructure.Communication.WebSocket;

/// <summary>
/// 【发送策略实现】WebSocket 服务端推送策略
/// 
/// 作为 WebSocket 服务器，等待客户端连接，并将采集数据推送给订阅的客户端
/// 
/// 通道配置说明：
///   Endpoint: WebSocket 路径，如 "/ws"
///   ConfigJson: {
///     "port": 5000,                    // WebSocket 服务端口（可选，默认使用 ASP.NET Core 监听端口）
///     "subscribeTopic": "device/data", // 默认订阅主题
///     "heartbeatInterval": 30000       // 心跳间隔（毫秒）
///   }
/// </summary>
public class WebSocketSendStrategy : ISendStrategy
{
    private readonly ILogger<WebSocketSendStrategy> _logger;
    private readonly WebSocketConnectionManager _connectionManager;
    private readonly ISendStrategyRegistry _sendStrategyRegistry;

    private string _subscribeTopic = "device/data";

    public WebSocketSendStrategy(
        ILogger<WebSocketSendStrategy> logger,
        WebSocketConnectionManager connectionManager,
        ISendStrategyRegistry sendStrategyRegistry)
    {
        _logger = logger;
        _connectionManager = connectionManager;
        _sendStrategyRegistry = sendStrategyRegistry;
    }

    /// <inheritdoc/>
    public string ProtocolName => "WebSocket";

    /// <inheritdoc/>
    public Task InitializeAsync(Channel channel, CancellationToken cancellationToken = default)
    {
        if (channel.EnableOfflineStorage)
            throw new InvalidOperationException("WebSocket 匿名主题广播没有应用层 ACK，不能启用离线可靠队列。");

        // 使用通道配置中的订阅主题
        _subscribeTopic = channel.WsSubscribeTopic ?? "device/data";

        _logger.LogInformation(
            "━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━\n" +
            "WebSocket 服务端策略已启动\n" +
            "  通道：{ChannelName}\n" +
            "  订阅地址：ws://<host>:5000/ws\n" +
            "  订阅主题：{Topic}\n" +
            "  \n" +
            "  客户端连接示例:\n" +
            "    Apifox: ws://localhost:5000/ws?topic={Topic}\n" +
            "    Header: X-Subscribe-Topic: {Topic}\n" +
            "━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━",
            channel.Name, _subscribeTopic, _subscribeTopic, _subscribeTopic);

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// 将采集数据推送给所有订阅了该主题的 WebSocket 客户端
    /// 包含所有数据点（即使质量为 Uncertain/Bad），确保数据结构完整
    /// </remarks>
    public async Task<SendResult> SendAsync(SendPackage package, CancellationToken cancellationToken = default)
    {
        try
        {
            // 构建推送数据（包含所有数据点，不过滤质量）
            // 格式统一为：{ "name": "DEV_SIMULATOR_001.DEV_SIMULATOR_001.Temperature", "value": 61.42, "unit": "℃", "quality": "Good" }
            var payload = new Dictionary<string, object?>
            {
                ["type"] = "data",
                ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["channelCode"] = package.Channel.Code,
                ["channelName"] = package.Channel.Name,
                ["data"] = package.DataList
                    .Select(d => new
                    {
                        name = d.Tag,  // 保持原有 Tag 字段，兼容既有接收端
                        displayName = string.IsNullOrWhiteSpace(d.DataPointName) ? d.Tag : d.DataPointName,
                        value = d.Value,
                        unit = d.Unit ?? string.Empty,
                        quality = d.Quality.ToString()
                    })
            };
            if (package.Channel.EnableOfflineStorage)
                payload["messageId"] = package.MessageId;

            var json = JsonSerializer.Serialize(payload);

            // 推送给订阅该主题的客户端
            var broadcast = await _connectionManager.BroadcastToTopicAsync(_subscribeTopic, json, cancellationToken);
            if (broadcast.SuccessCount == 0)
                return SendResult.Failure(
                    broadcast.RequestedCount == 0
                        ? "No WebSocket subscriber matched the topic; the snapshot was skipped."
                        : "No WebSocket subscriber accepted the snapshot.",
                    countsAsDeliveryAttempt: false);

            var dataCount = package.DataList.Count();
            var result = SendResult.Success(broadcast.SuccessCount * dataCount);
            result.FailedCount = broadcast.FailedCount * dataCount;
            if (broadcast.FailedCount > 0)
            {
                result.IsSuccess = false;
                result.ErrorMessage = $"WebSocket broadcast partially failed: {broadcast.SuccessCount} client(s) received the frame; {broadcast.FailedCount} failed.";
            }
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "WebSocket 推送失败，通道：{Channel}", package.Channel.Name);
            return SendResult.Failure(ex.Message);
        }
    }

    /// <inheritdoc/>
    public async Task DisposeAsync()
    {
        // 客户端由连接管理器和宿主连接生命周期持有；通道停止只释放本策略，不关闭共享主题订阅者。
        _logger.LogInformation("WebSocket 服务端策略已停止");
    }
}
