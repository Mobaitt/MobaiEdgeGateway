// 业务说明：本通信适配模块负责MQTT 连接、订阅采集与遥测发送的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using System.Text.Json;

namespace EdgeGateway.Infrastructure.Communication.Mqtt;
/// <summary>
/// 声明MQTT 连接、订阅采集与遥测发送运行所需的配置项，并集中表达默认值及其业务用途。
/// </summary>

internal sealed class MqttSubscriptionConfiguration
{
    /// <summary>设备遥测订阅主题，必须与发送端发布的数据主题相匹配。</summary>
    public string Topic { get; init; } = "edge/telemetry";
    /// <summary>连接 Broker 时使用的客户端标识；配置为空时由运行时生成。</summary>
    public string? ClientId { get; init; }
    /// <summary>Broker 身份验证用户名，通过设备连接配置提供。</summary>
    public string? Username { get; init; }
    /// <summary>Broker 身份验证口令；应由安全配置源注入且不得记录到日志。</summary>
    public string? Password { get; init; }
    /// <summary>订阅服务质量级别，决定 Broker 对消息交付的协议确认方式。</summary>
    public int Qos { get; init; } = 1;
    /// <summary>是否使用 TLS 保护客户端与 Broker 之间的连接。</summary>
    public bool UseTls { get; init; }

    public static MqttSubscriptionConfiguration Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new MqttSubscriptionConfiguration();
        return JsonSerializer.Deserialize<MqttSubscriptionConfiguration>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? new MqttSubscriptionConfiguration();
    }
}
