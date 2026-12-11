using EdgeGateway.Application.Devices.Runtime;

namespace EdgeGateway.Runtime.Devices;

public sealed class RuntimeDeviceState
{
    private readonly object _syncRoot = new();
    private readonly Queue<(int SuccessCount, int FailureCount)> _readResults = new();

    public int DeviceId { get; }
    public string DeviceName { get; set; }
    public string Status { get; private set; } = DeviceRuntimeStatus.Stopped;
    public string StatusMessage { get; private set; } = "未运行";
    public string? LastError { get; private set; }
    public DateTime? LastConnectedAt { get; private set; }
    public DateTime? LastReadAt { get; private set; }
    public DateTime? LastFailureAt { get; private set; }
    public DateTime StatusChangedAt { get; private set; } = DateTime.UtcNow;
    public int ConsecutiveReadFailures { get; private set; }
    public double ReadFailureRatePercent { get; private set; }
    public int CurrentReconnectRound { get; set; }
    public int CurrentReconnectAttempt { get; set; }
    public bool IsConnected { get; private set; }

    private RuntimeDeviceState(int deviceId, string deviceName)
    {
        DeviceId = deviceId;
        DeviceName = deviceName;
    }

    public static RuntimeDeviceState Create(int deviceId, string deviceName) => new(deviceId, deviceName);

    public void SetStatus(string status, string message)
    {
        lock (_syncRoot)
        {
            Status = status;
            StatusMessage = message;
            StatusChangedAt = DateTime.UtcNow;
        }
    }

    public void MarkConnected()
    {
        lock (_syncRoot)
        {
            IsConnected = true;
            LastConnectedAt = DateTime.UtcNow;
            LastError = null;
            CurrentReconnectRound = 0;
            CurrentReconnectAttempt = 0;
            ConsecutiveReadFailures = 0;
            Status = DeviceRuntimeStatus.Running;
            StatusMessage = "设备运行中";
            StatusChangedAt = DateTime.UtcNow;
        }
    }

    public void MarkDisconnected()
    {
        lock (_syncRoot)
        {
            IsConnected = false;
        }
    }

    public void MarkConnectFailure(string error)
    {
        lock (_syncRoot)
        {
            IsConnected = false;
            LastError = error;
            LastFailureAt = DateTime.UtcNow;
            Status = DeviceRuntimeStatus.Reconnecting;
            StatusMessage = "连接失败，正在重连";
            StatusChangedAt = DateTime.UtcNow;
        }
    }

    public void MarkReadSuccess()
    {
        lock (_syncRoot)
        {
            IsConnected = true;
            LastReadAt = DateTime.UtcNow;
            LastError = null;
            ConsecutiveReadFailures = 0;
            Status = DeviceRuntimeStatus.Running;
            StatusMessage = "设备运行中";
            StatusChangedAt = DateTime.UtcNow;
            EnqueueReadResult(1, 0);
        }
    }

    public void MarkReadBatchResult(int successCount, int failureCount, string? error, bool connectionHealthy)
    {
        successCount = Math.Max(0, successCount);
        failureCount = Math.Max(0, failureCount);
        if (successCount + failureCount == 0)
            return;

        lock (_syncRoot)
        {
            IsConnected = connectionHealthy;
            if (successCount > 0)
                LastReadAt = DateTime.UtcNow;

            if (failureCount > 0)
            {
                LastError = error ?? "一个或多个数据点读取失败";
                LastFailureAt = DateTime.UtcNow;
                ConsecutiveReadFailures = successCount == 0 ? ConsecutiveReadFailures + 1 : 0;
                Status = DeviceRuntimeStatus.Warning;
                StatusMessage = successCount == 0 ? "数据点读取失败" : "部分数据点读取异常";
            }
            else
            {
                LastError = null;
                ConsecutiveReadFailures = 0;
                Status = connectionHealthy ? DeviceRuntimeStatus.Running : DeviceRuntimeStatus.Warning;
                StatusMessage = connectionHealthy ? "设备运行中" : "通信链路异常";
            }

            StatusChangedAt = DateTime.UtcNow;
            EnqueueReadResult(successCount, failureCount);
        }
    }

    public void MarkReadFailure(string error, int consecutiveFailures)
    {
        lock (_syncRoot)
        {
            LastError = error;
            LastFailureAt = DateTime.UtcNow;
            ConsecutiveReadFailures = consecutiveFailures;
            Status = DeviceRuntimeStatus.Warning;
            StatusMessage = "读取异常";
            StatusChangedAt = DateTime.UtcNow;
            EnqueueReadResult(0, 1);
        }
    }

    public void ResetReadFailureWindow()
    {
        lock (_syncRoot)
        {
            _readResults.Clear();
            ReadFailureRatePercent = 0;
            ConsecutiveReadFailures = 0;
        }
    }

    public bool ShouldReconnectByFailureRate(int windowSize, double thresholdPercent)
    {
        lock (_syncRoot)
        {
            if (_readResults.Count < windowSize)
                return false;

            return ReadFailureRatePercent >= thresholdPercent;
        }
    }

    public RuntimeDeviceSnapshot ToSnapshot()
    {
        lock (_syncRoot)
        {
            return new RuntimeDeviceSnapshot
            {
                Status = Status,
                StatusMessage = StatusMessage,
                LastError = LastError,
                LastConnectedAt = LastConnectedAt,
                LastReadAt = LastReadAt,
                LastFailureAt = LastFailureAt,
                StatusChangedAt = StatusChangedAt,
                ConsecutiveReadFailures = ConsecutiveReadFailures,
                ReadFailureRatePercent = ReadFailureRatePercent,
                CurrentReconnectRound = CurrentReconnectRound,
                CurrentReconnectAttempt = CurrentReconnectAttempt,
                IsConnected = IsConnected
            };
        }
    }

    private void EnqueueReadResult(int successCount, int failureCount)
    {
        _readResults.Enqueue((successCount, failureCount));
        while (_readResults.Count > 1000)
            _readResults.Dequeue();

        if (_readResults.Count == 0)
        {
            ReadFailureRatePercent = 0;
            return;
        }

        var totalSuccesses = _readResults.Sum(result => result.SuccessCount);
        var totalFailures = _readResults.Sum(result => result.FailureCount);
        var total = totalSuccesses + totalFailures;
        ReadFailureRatePercent = total == 0 ? 0 : totalFailures * 100d / total;
    }
}
