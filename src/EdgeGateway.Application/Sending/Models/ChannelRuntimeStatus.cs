// 业务说明：为通道管理和健康检查提供入口、发送循环及协议连接的独立真实状态。
namespace EdgeGateway.Application.Sending.Models;

/// <summary>描述单个发送通道的本地入队入口、Worker 与传输连接状态。</summary>
public sealed record ChannelRuntimeStatus(
    bool IngressReady,
    string WorkerState,
    string TransportState,
    long WorkerRestartCount,
    long Generation,
    bool ResourcesReleased,
    string? LastError,
    DateTimeOffset? LastSuccessAt,
    DateTimeOffset? NextRetryAt,
    string? ConfigurationErrorCode,
    string? ConfigurationError);
