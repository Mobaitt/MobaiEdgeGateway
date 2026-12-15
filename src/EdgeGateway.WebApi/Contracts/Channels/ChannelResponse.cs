// 业务说明：本 Web API 模块处理发送通道的数据路由、排队与协议投递的 HTTP 边界，校验请求和访问权限后调用应用业务并返回稳定契约。
namespace EdgeGateway.WebApi.Contracts.Channels;

/// <summary>发送通道详情响应</summary>
public class ChannelResponse
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
    public string? Description { get; set; }

    /// <summary>发送协议名称（字符串，如 "Mqtt"）</summary>
    public string Protocol { get; set; } = string.Empty;

    /// <summary>发送协议枚举值（数字）</summary>
    public int ProtocolValue { get; set; }

    /// <summary>连接地址（Endpoint）</summary>
    public string Endpoint { get; set; } = string.Empty;

    // MQTT 配置
    /// <summary>MQTT 主题</summary>
    public string? MqttTopic { get; set; }

    /// <summary>MQTT 客户端 ID</summary>
    public string? MqttClientId { get; set; }

    /// <summary>MQTT 用户名</summary>
    public string? MqttUsername { get; set; }

    /// <summary>MQTT 密码不随通道查询返回，避免凭证暴露。</summary>
    public string? MqttPassword { get; set; }

    /// <summary>指示 MQTT 密码是否已在服务端配置。</summary>
    public bool HasMqttPassword { get; set; }

    /// <summary>MQTT QoS (0,1,2)</summary>
    public int? MqttQos { get; set; }

    // HTTP 配置
    /// <summary>HTTP 方法 (GET/POST)</summary>
    public string? HttpMethod { get; set; }

    /// <summary>HTTP Token 不随通道查询返回，避免凭证暴露。</summary>
    public string? HttpToken { get; set; }

    /// <summary>指示 HTTP Token 是否已在服务端配置。</summary>
    public bool HasHttpToken { get; set; }

    /// <summary>HTTP 超时时间 (毫秒)</summary>
    public int? HttpTimeout { get; set; }

    /// <summary>HTTP 模式 (client/server)</summary>
    public string? HttpMode { get; set; }

    /// <summary>是否允许匿名读取此 HTTP 服务端通道的数据。</summary>
    public bool HttpAllowAnonymous { get; set; }

    // WebSocket 配置
    /// <summary>WebSocket 订阅主题</summary>
    public string? WsSubscribeTopic { get; set; }

    /// <summary>WebSocket 心跳间隔 (毫秒)</summary>
    public int? WsHeartbeatInterval { get; set; }

    // 本地文件配置
    /// <summary>文件格式 (json/csv)</summary>
    public string? FileFormat { get; set; }

    /// <summary>文件保存路径</summary>
    public string? FilePath { get; set; }

    public bool IsEnabled { get; set; }

    public int SendIntervalMs { get; set; }

    public int SendTimeoutMs { get; set; }

    public bool EnableOfflineStorage { get; set; }

    /// <summary>可靠队列的确认边界；MQTT QoS 确认代表 Broker 协议确认，不代表业务系统已处理。</summary>
    public string? ReliableConfirmationBoundary { get; set; }

    public int MaxRetries { get; set; }

    /// <summary>已绑定的数据点数量</summary>
    public int MappedDataPointCount { get; set; }

    /// <summary>本地通道配置是否已建立可接收数据的路由入口。</summary>
    public bool IngressReady { get; set; }

    /// <summary>发送循环的实际状态，例如 Running、Quarantined 或 Stopped。</summary>
    public string WorkerState { get; set; } = "Stopped";

    /// <summary>协议连接的实际观测状态；不支持上报的协议显示 NotReported。</summary>
    public string TransportState { get; set; } = "Unknown";

    /// <summary>发送循环意外退出后已恢复的次数。</summary>
    public long WorkerRestartCount { get; set; }

    /// <summary>当前可靠队列配置代际；旧 Worker 不得向新代际投递。</summary>
    public long Generation { get; set; }

    /// <summary>通道是否仍持有发送 Worker 或协议资源。</summary>
    public bool ResourcesReleased { get; set; }

    /// <summary>最近一次脱敏发送故障原因。</summary>
    public string? LastError { get; set; }

    /// <summary>最近一次成功完成协议发送的 UTC 时间。</summary>
    public DateTimeOffset? LastSuccessAt { get; set; }

    /// <summary>初始化失败后的下一次自动重试时间。</summary>
    public DateTimeOffset? NextRetryAt { get; set; }

    /// <summary>可靠队列能力配置错误；存在时通道不会接收新消息或自动投递。</summary>
    public string? ConfigurationErrorCode { get; set; }

    /// <summary>可靠队列能力配置错误原因；存在时通道不会接收新消息或自动投递。</summary>
    public string? ConfigurationError { get; set; }

    public DateTime CreatedAt { get; set; }
}
