// 业务说明：本应用模块编排设备配置、运行状态与生命周期的业务流程，集中执行规则校验并通过抽象接口调用运行能力。
using System.Collections.Concurrent;
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Collection.Models;

namespace EdgeGateway.Application.Devices.Runtime;
/// <summary>
/// 提供应用层读取设备当前运行状态时使用的不可变快照。
/// </summary>

public sealed class RuntimeDeviceSnapshot
{
    public string Status { get; init; } = DeviceRuntimeStatus.Stopped;
    public string StatusMessage { get; init; } = "未运行";
    public string? LastError { get; init; }
    public DateTime? LastConnectedAt { get; init; }
    public DateTime? LastReadAt { get; init; }
    public DateTime? LastFailureAt { get; init; }
    public DateTime StatusChangedAt { get; init; }
    public int ConsecutiveReadFailures { get; init; }
    public double ReadFailureRatePercent { get; init; }
    public int CurrentReconnectRound { get; init; }
    public int CurrentReconnectAttempt { get; init; }
    public bool IsConnected { get; init; }
    /// <summary>采集主任务及其拥有的处理任务是否实际结束。</summary>
    public bool CollectionStopped { get; init; }
    /// <summary>停机期间已接受的原始样本是否按策略全部处理完毕。</summary>
    public bool ProcessingDrained { get; init; }
    /// <summary>当前设备的逻辑通信会话或共享连接租约是否已释放。</summary>
    public bool SessionReleased { get; init; }
    /// <summary>释放逻辑会话后底层物理通信资源的状态。</summary>
    public PhysicalConnectionState PhysicalConnectionState { get; init; } = PhysicalConnectionState.Unknown;
    /// <summary>停机期间采集、排空、断开或资源释放阶段的有界错误摘要。</summary>
    public IReadOnlyList<string> FailureDetails { get; init; } = Array.Empty<string>();
    /// <summary>当前设备会话累计的点位处理异常数及其最近错误。</summary>
    public long TotalProcessingFailures { get; init; }
    public long ConsecutiveProcessingFailures { get; init; }
    public ProcessingFailureSummary? LastProcessingFailure { get; init; }
    /// <summary>固定容量的最近点位处理异常摘要，不含负载和异常对象。</summary>
    public IReadOnlyList<ProcessingFailureSummary> RecentProcessingFailures { get; init; } = Array.Empty<ProcessingFailureSummary>();

    /// <summary>
    /// 创建表示设备当前未运行且无有效采集状态的快照。
    /// </summary>
    public static RuntimeDeviceSnapshot Stopped() => new()
    {
        Status = DeviceRuntimeStatus.Stopped,
        StatusMessage = "未运行",
        StatusChangedAt = DateTime.UtcNow
    };
}
