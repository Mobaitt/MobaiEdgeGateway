// 业务说明：本通信适配模块负责MQTT 连接、订阅采集与遥测发送的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using EdgeGateway.Application.Abstractions.Sending;
using EdgeGateway.Application.Sending.Models;
using EdgeGateway.Domain.Channels;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using EdgeGateway.Application.Configuration;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Protocol;

namespace EdgeGateway.Infrastructure.Communication.Mqtt;

/// <summary>通过 MQTT Broker 发布采集数据，每个通道持有独立连接。</summary>
public class MqttSendStrategy : ISendStrategy, ITransportAwareSendStrategy
{
    private readonly ILogger<MqttSendStrategy> _logger;
    private readonly GatewayIdentityOptions _gatewayIdentity;
    private readonly SemaphoreSlim _connectionLock = new(1, 1);
    private IMqttClient? _client;
    private MqttClientOptions? _options;
    private string _topic = "edge/data";
    private MqttQualityOfServiceLevel _qos;
    private int _connectionFailureCount;
    private int _connecting;
    private DateTimeOffset _nextConnectionAttemptAt;

    public MqttSendStrategy(ILogger<MqttSendStrategy> logger, IOptions<GatewayOptions>? gatewayOptions = null)
    {
        _logger = logger;
        _gatewayIdentity = gatewayOptions?.Value.Identity ?? new GatewayIdentityOptions();
    }
    public string ProtocolName => "Mqtt";

    /// <summary>区分本地已准备、正在连接、已连接及 Broker 暂不可用状态。</summary>
    public string TransportState
    {
        get
        {
            if (Volatile.Read(ref _connecting) != 0)
                return "Connecting";
            var client = Volatile.Read(ref _client);
            return client is null ? "NotPrepared" : client.IsConnected ? "Online" : "Offline";
        }
    }

    public async Task InitializeAsync(Channel channel, CancellationToken cancellationToken = default)
    {
        var endpoint = channel.Endpoint.Contains("://") ? channel.Endpoint : $"mqtt://{channel.Endpoint}";
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "mqtt" && uri.Scheme != "mqtts") || string.IsNullOrWhiteSpace(uri.Host) ||
            uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.UserInfo))
            throw new ArgumentException("MQTT endpoint must be mqtt://host:port or mqtts://host:port.");

        var qos = channel.MqttQos ?? 0;
        if (qos is < 0 or > 2)
            throw new ArgumentException("MQTT QoS must be 0, 1 or 2.");
        var topic = string.IsNullOrWhiteSpace(channel.MqttTopic) ? "edge/data" : channel.MqttTopic;
        if (topic.IndexOfAny(['+', '#', '\0']) >= 0)
            throw new ArgumentException("MQTT publish topic cannot contain wildcards or null characters.");

        var options = new MqttClientOptionsBuilder()
            .WithTcpServer(uri.Host, uri.Port > 0 ? uri.Port : uri.Scheme == "mqtts" ? 8883 : 1883)
            .WithClientId(string.IsNullOrWhiteSpace(channel.MqttClientId)
                ? $"edge-{channel.Id}-{Guid.NewGuid():N}" : channel.MqttClientId)
            .WithTimeout(TimeSpan.FromSeconds(10));
        if (!string.IsNullOrEmpty(channel.MqttUsername))
            options.WithCredentials(channel.MqttUsername, channel.MqttPassword);
        if (uri.Scheme == "mqtts")
            options.WithTlsOptions(tls => tls.UseTls());

        await _connectionLock.WaitAsync(cancellationToken);
        try
        {
            _client?.Dispose();
            _client = new MqttFactory().CreateMqttClient();
            _options = options.Build();
            _topic = topic;
            _qos = (MqttQualityOfServiceLevel)qos;
            _connectionFailureCount = 0;
            _nextConnectionAttemptAt = DateTimeOffset.MinValue;
            _logger.LogInformation("MQTT 通道 [{ChannelName}] 本地发送配置已准备，网络连接将在发送 Worker 中建立", channel.Name);
        }
        catch
        {
            _client?.Dispose();
            _client = null;
            throw;
        }
        finally { _connectionLock.Release(); }
    }

    /// <summary>在可靠 Worker 领取消息前建立 Broker 连接，离线失败只触发退避而不占用队列重试。</summary>
    public async Task<bool> EnsureTransportReadyAsync(CancellationToken cancellationToken = default)
    {
        await _connectionLock.WaitAsync(cancellationToken);
        try
        {
            return await EnsureConnectedLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { _connectionLock.Release(); }
    }

    public async Task<SendResult> SendAsync(SendPackage package, CancellationToken cancellationToken = default)
    {
        await _connectionLock.WaitAsync(cancellationToken);
        try
        {
            if (_client == null || _options == null)
                return SendResult.Failure("MQTT channel is not initialized.");
            if (!await EnsureConnectedLockedAsync(cancellationToken).ConfigureAwait(false))
                return SendResult.Failure("MQTT transport is offline; the reliable message was not published.", countsAsDeliveryAttempt: false);

            var data = package.DataList.ToList();
            var payload = new Dictionary<string, object?>
            {
                ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["gatewayId"] = _gatewayIdentity.Id,
                ["data"] = data.Select(d => new
                {
                    name = d.Tag,
                    displayName = string.IsNullOrWhiteSpace(d.DataPointName) ? d.Tag : d.DataPointName,
                    value = d.Value, unit = d.Unit ?? string.Empty,
                    quality = d.Quality.ToString()
                })
            };
            if (package.Channel.EnableOfflineStorage)
                payload["messageId"] = package.MessageId;
            var json = JsonSerializer.Serialize(payload);
            var message = new MqttApplicationMessageBuilder()
                .WithTopic(_topic).WithPayload(json).WithQualityOfServiceLevel(_qos).Build();
            var result = await _client.PublishAsync(message, cancellationToken);
            if ((int)result.ReasonCode >= 128)
                return SendResult.Failure($"MQTT publish rejected: {result.ReasonCode}");
            return SendResult.Success(data.Count);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "MQTT send failed for channel {Channel}", package.Channel.Name);
            return SendResult.Failure(ex.Message);
        }
        finally { _connectionLock.Release(); }
    }

    private async Task<bool> EnsureConnectedLockedAsync(CancellationToken cancellationToken)
    {
        if (_client == null || _options == null)
            return false;
        if (_client.IsConnected)
            return true;
        if (DateTimeOffset.UtcNow < _nextConnectionAttemptAt)
            return false;

        try
        {
            Interlocked.Exchange(ref _connecting, 1);
            await _client.ConnectAsync(_options, cancellationToken).ConfigureAwait(false);
            _connectionFailureCount = 0;
            _nextConnectionAttemptAt = DateTimeOffset.MinValue;
            _logger.LogInformation("MQTT Broker 连接已建立");
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _connectionFailureCount = Math.Min(_connectionFailureCount + 1, 10);
            var baseDelayMs = Math.Min(60000, 500 * (1 << (_connectionFailureCount - 1)));
            var jitteredDelayMs = (int)(baseDelayMs * (0.8 + Random.Shared.NextDouble() * 0.4));
            _nextConnectionAttemptAt = DateTimeOffset.UtcNow.AddMilliseconds(jitteredDelayMs);
            _logger.LogWarning("MQTT Broker 暂不可用；将在约 {RetryDelayMs}ms 后重试。原因：{ErrorType}",
                jitteredDelayMs, exception.GetType().Name);
            return false;
        }
        finally
        {
            Interlocked.Exchange(ref _connecting, 0);
        }
    }

    public async Task DisposeAsync()
    {
        await _connectionLock.WaitAsync();
        try
        {
            if (_client != null)
            {
                try
                {
                    if (_client.IsConnected)
                    {
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        await _client.DisconnectAsync(new MqttClientDisconnectOptions(), timeout.Token);
                    }
                }
                finally { _client.Dispose(); _client = null; }
            }
        }
        finally { _connectionLock.Release(); }
    }
}
