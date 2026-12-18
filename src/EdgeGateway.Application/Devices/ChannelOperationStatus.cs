// 业务说明：向通道管理页面返回持久化变更进度，不暴露连接凭据或内部指纹。
namespace EdgeGateway.Application.Devices;

/// <summary>描述已提交通道变更的目标代际、恢复状态和下一次尝试时间。</summary>
public sealed record ChannelOperationStatus(
    string OperationId,
    int ChannelId,
    long TargetRevision,
    string OperationType,
    string Status,
    int Attempts,
    string? LastFailure,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc,
    DateTime? NextAttemptAtUtc,
    DateTime? CompletedAtUtc,
    string RuntimeWorkerState,
    string RuntimeTransportState,
    bool RuntimeIngressReady,
    long RuntimeGeneration,
    bool RuntimeResourcesReleased);
