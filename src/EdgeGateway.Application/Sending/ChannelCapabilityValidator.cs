// 业务说明：统一判定发送通道是否具备可靠队列所需的确认边界，供管理接口、路由准备和入队入口复用。
using EdgeGateway.Domain.Channels;

namespace EdgeGateway.Application.Sending;

/// <summary>描述可靠队列配置是否可用及其可观测的发送确认边界。</summary>
public sealed record ChannelCapabilityValidationResult(
    bool IsSupported,
    string? ErrorCode,
    string? ErrorMessage,
    string ConfirmationBoundary);

/// <summary>依据当前发送策略真实提供的结果确认语义验证可靠队列配置。</summary>
public static class ChannelCapabilityValidator
{
    public const string UnsupportedCode = "CHANNEL_CAPABILITY_UNSUPPORTED";

    /// <summary>校验可靠队列能否使用当前通道策略，不建立连接也不更改持久状态。</summary>
    public static ChannelCapabilityValidationResult Validate(Channel channel) =>
        Validate(channel.Protocol, channel.EnableOfflineStorage, channel.MqttQos, channel.HttpMode);

    /// <summary>校验 API 请求中的协议参数，保证 API 与运行时给出相同业务结论。</summary>
    public static ChannelCapabilityValidationResult Validate(
        SendProtocol protocol,
        bool reliableQueueEnabled,
        int? mqttQos,
        string? httpMode)
    {
        if (!reliableQueueEnabled)
            return new(true, null, null, "BestEffort");

        return protocol switch
        {
            SendProtocol.Mqtt when mqttQos is 1 or 2 =>
                new(true, null, null, $"MqttQos{mqttQos}BrokerAcknowledgement"),
            SendProtocol.Mqtt => Unsupported("启用可靠队列时 MQTT QoS 必须为 1 或 2。"),
            SendProtocol.Http when string.Equals(httpMode?.Trim(), "client", StringComparison.OrdinalIgnoreCase) =>
                new(true, null, null, "HttpSuccessfulResponse"),
            SendProtocol.Http when string.Equals(httpMode?.Trim(), "server", StringComparison.OrdinalIgnoreCase) =>
                Unsupported("HTTP 服务端模式没有远端发送确认，不能启用可靠队列。"),
            SendProtocol.Http => Unsupported("HTTP 可靠发送仅支持 client 模式。"),
            SendProtocol.LocalFile =>
                new(true, null, null, "FileAppendCompleted"),
            SendProtocol.WebSocket =>
                Unsupported("WebSocket 主题广播没有应用层 ACK，不能启用可靠队列。"),
            _ => Unsupported($"协议 {protocol} 没有已定义的可靠发送确认能力。")
        };
    }

    private static ChannelCapabilityValidationResult Unsupported(string message) =>
        new(false, UnsupportedCode, message, "Unsupported");
}
