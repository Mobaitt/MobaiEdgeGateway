using System.Collections.Concurrent;

namespace EdgeGateway.Application.Devices.Runtime;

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

    public static RuntimeDeviceSnapshot Stopped() => new()
    {
        Status = DeviceRuntimeStatus.Stopped,
        StatusMessage = "未运行",
        StatusChangedAt = DateTime.UtcNow
    };
}
