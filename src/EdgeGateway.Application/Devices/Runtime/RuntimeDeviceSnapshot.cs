// 业务说明：本应用模块编排设备配置、运行状态与生命周期的业务流程，集中执行规则校验并通过抽象接口调用运行能力。
using System.Collections.Concurrent;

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
