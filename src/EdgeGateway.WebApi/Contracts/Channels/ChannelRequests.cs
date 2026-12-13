// 业务说明：本 Web API 模块处理发送通道的数据路由、排队与协议投递的 HTTP 边界，校验请求和访问权限后调用应用业务并返回稳定契约。
using EdgeGateway.Domain.Channels;
using System.ComponentModel.DataAnnotations;

namespace EdgeGateway.WebApi.Contracts.Channels;

/// <summary>创建发送通道请求</summary>
public class CreateChannelRequest : IValidatableObject
{
    /// <summary>通道名称（如 "云端 MQTT"）</summary>
    [Required(ErrorMessage = "通道名称不能为空")]
    [MaxLength(100)]
    public string Name { get; set; } = string.Empty;

    /// <summary>通道编码（全局唯一）</summary>
    [Required(ErrorMessage = "通道编码不能为空")]
    [MaxLength(50)]
    public string Code { get; set; } = string.Empty;

    /// <summary>描述（可选）</summary>
    public string? Description { get; set; }

    /// <summary>发送协议（1=Mqtt 2=Http 3=Kafka 4=LocalFile 5=WebSocket）</summary>
    [Required(ErrorMessage = "发送协议不能为空")]
    public SendProtocol Protocol { get; set; }

    /// <summary>
    /// 连接地址（Endpoint）
    /// 示例：mqtt://broker.example.com:1883 | https://api.example.com/upload | ./output/data.json
    /// </summary>
    [Required(ErrorMessage = "连接地址不能为空")]
    [MaxLength(500)]
    public string Endpoint { get; set; } = string.Empty;

    // MQTT 配置
    /// <summary>MQTT 主题</summary>
    public string? MqttTopic { get; set; }

    /// <summary>MQTT 客户端 ID</summary>
    public string? MqttClientId { get; set; }

    /// <summary>MQTT 用户名</summary>
    public string? MqttUsername { get; set; }

    /// <summary>MQTT 密码</summary>
    public string? MqttPassword { get; set; }

    /// <summary>明确清除已保存 MQTT 密码；未设置时，更新请求留空表示保留原凭证。</summary>
    public bool ClearMqttPassword { get; set; }

    /// <summary>MQTT QoS (0,1,2)</summary>
    public int? MqttQos { get; set; }

    // HTTP 配置
    /// <summary>HTTP 方法 (GET/POST)</summary>
    public string? HttpMethod { get; set; } = "POST";

    /// <summary>HTTP 认证 Token</summary>
    public string? HttpToken { get; set; }

    /// <summary>明确清除已保存 HTTP Token；未设置时，更新请求留空表示保留原凭证。</summary>
    public bool ClearHttpToken { get; set; }

    /// <summary>HTTP 超时时间 (毫秒)</summary>
    public int? HttpTimeout { get; set; } = 5000;

    /// <summary>HTTP 模式 (client/server)</summary>
    public string? HttpMode { get; set; } = "client";

    // WebSocket 配置
    /// <summary>WebSocket 订阅主题</summary>
    public string? WsSubscribeTopic { get; set; }

    /// <summary>WebSocket 心跳间隔 (毫秒)</summary>
    public int? WsHeartbeatInterval { get; set; } = 30000;

    // 本地文件配置
    /// <summary>文件格式 (json/csv)</summary>
    public string? FileFormat { get; set; } = "json";

    /// <summary>文件保存路径</summary>
    public string? FilePath { get; set; } = "./output/data.json";

    /// <summary>是否启用（默认启用）</summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>通道发送周期（毫秒）；0 表示每个新快照到达时发送。</summary>
    [Range(0, 3600000, ErrorMessage = "发送间隔必须在 0 到 3600000 毫秒之间")]
    public int SendIntervalMs { get; set; }

    /// <summary>单次通道发送超时（毫秒）。</summary>
    [Range(100, 120000, ErrorMessage = "发送超时必须在 100 到 120000 毫秒之间")]
    public int SendTimeoutMs { get; set; } = 5000;

    /// <summary>是否启用持久化离线队列。</summary>
    public bool EnableOfflineStorage { get; set; }

    /// <summary>达到该重试次数后将消息移入死信队列。</summary>
    [Range(0, 100)]
    public int MaxRetries { get; set; } = 10;

    /// <summary>
    /// 校验发送通道协议、目标地址和运行模式等业务参数。
    /// </summary>
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!EnableOfflineStorage)
            yield break;

        if (Protocol == SendProtocol.Mqtt && MqttQos.GetValueOrDefault() == 0)
            yield return new ValidationResult("启用可靠队列时 MQTT QoS 必须为 1 或 2", [nameof(MqttQos)]);

        if (Protocol == SendProtocol.Http && string.Equals(HttpMode, "server", StringComparison.OrdinalIgnoreCase))
            yield return new ValidationResult("HTTP 服务端模式不提供发送确认，不能启用离线可靠队列", [nameof(HttpMode)]);

        if (Protocol == SendProtocol.WebSocket)
            yield return new ValidationResult("WebSocket 主题广播没有应用层 ACK，不能启用离线可靠队列", [nameof(EnableOfflineStorage)]);
    }
}
