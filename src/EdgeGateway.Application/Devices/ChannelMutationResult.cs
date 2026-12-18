// 业务说明：向管理接口返回通道配置保存和运行时应用的分离状态，避免把待恢复配置误报为已生效。
namespace EdgeGateway.Application.Devices;

/// <summary>通道持久化变更及其运行时/队列应用状态。</summary>
public sealed record ChannelMutationResult(
    string OperationId,
    bool Applied,
    string Status,
    string? Message,
    long TargetRevision = 0,
    int ChannelId = 0,
    string? RuntimeWorkerState = null,
    string? RuntimeTransportState = null,
    bool RuntimeIngressReady = false,
    long RuntimeGeneration = 0,
    bool RuntimeResourcesReleased = false);
