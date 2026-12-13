// 业务说明：本运行时模块负责设备配置、运行状态与生命周期的调度和状态维护，协调异步任务并保证配置变更与设备生命周期一致。
using EdgeGateway.Application.Devices.Runtime;
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Collection.Models;

namespace EdgeGateway.Runtime.Devices;
/// <summary>
/// 保存设备运行时的连接、采集和最近错误等状态快照。
/// </summary>

public sealed class RuntimeDeviceState
{
    private readonly object _syncRoot = new();
    private readonly Queue<(int SuccessCount, int FailureCount)> _readResults = new();
    private readonly Queue<ProcessingFailureSummary> _processingFailures = new();
    private readonly int _recentProcessingFailureCapacity;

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
    public bool CollectionStopped { get; private set; }
    public bool ProcessingDrained { get; private set; }
    public bool SessionReleased { get; private set; }
    public PhysicalConnectionState PhysicalConnectionState { get; private set; } = PhysicalConnectionState.Unknown;
    public IReadOnlyList<string> FailureDetails { get; private set; } = Array.Empty<string>();
    public long TotalProcessingFailures { get; private set; }
    public long ConsecutiveProcessingFailures { get; private set; }
    public ProcessingFailureSummary? LastProcessingFailure { get; private set; }

    private RuntimeDeviceState(int deviceId, string deviceName, int recentProcessingFailureCapacity)
    {
        DeviceId = deviceId;
        DeviceName = deviceName;
        _recentProcessingFailureCapacity = Math.Clamp(recentProcessingFailureCapacity, 1, 10000);
    }

    /// <summary>
    /// 根据设备配置创建初始运行状态。
    /// </summary>
    public static RuntimeDeviceState Create(int deviceId, string deviceName, int recentProcessingFailureCapacity = 100) =>
        new(deviceId, deviceName, recentProcessingFailureCapacity);

    /// <summary>
    /// 更新设备运行状态并同步状态变更时间。
    /// </summary>
    public void SetStatus(string status, string message)
    {
        lock (_syncRoot)
        {
            Status = status;
            StatusMessage = message;
            StatusChangedAt = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// 记录设备连接成功并清除连接失败状态。
    /// </summary>
    public void MarkConnected()
    {
        lock (_syncRoot)
        {
            IsConnected = true;
            CollectionStopped = false;
            ProcessingDrained = false;
            SessionReleased = false;
            PhysicalConnectionState = PhysicalConnectionState.Unknown;
            FailureDetails = Array.Empty<string>();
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

    /// <summary>
    /// 记录设备主动断开或停止采集的状态。
    /// </summary>
    public void MarkDisconnected()
    {
        lock (_syncRoot)
        {
            IsConnected = false;
        }
    }

    /// <summary>写入采集、队列排空、逻辑会话和物理连接的独立关闭结果。</summary>
    public void SetShutdownResult(
        bool collectionStopped,
        bool processingDrained,
        bool sessionReleased,
        PhysicalConnectionState physicalConnectionState,
        IReadOnlyList<string> failureDetails)
    {
        lock (_syncRoot)
        {
            CollectionStopped = collectionStopped;
            ProcessingDrained = processingDrained;
            SessionReleased = sessionReleased;
            PhysicalConnectionState = physicalConnectionState;
            FailureDetails = failureDetails.Take(16).ToArray();
            IsConnected = false;
            if (FailureDetails.Count > 0 || !sessionReleased || physicalConnectionState == PhysicalConnectionState.Quarantined)
            {
                LastError = FailureDetails.FirstOrDefault() ?? "设备通信资源仍处于隔离状态";
                LastFailureAt = DateTime.UtcNow;
                Status = DeviceRuntimeStatus.Error;
                StatusMessage = "采集已停止，但数据排空或通信资源释放未全部完成";
            }
            else
            {
                Status = DeviceRuntimeStatus.Stopped;
                StatusMessage = physicalConnectionState switch
                {
                    PhysicalConnectionState.SharedInUse => "设备采集已停止，逻辑会话已释放，物理连接仍由其他设备共享",
                    PhysicalConnectionState.Closed => "设备采集已停止，物理连接已关闭",
                    PhysicalConnectionState.NotOwned => "设备采集已停止，未持有物理连接",
                    _ => "设备采集已停止，逻辑会话已释放，物理连接状态未知"
                };
            }
            StatusChangedAt = DateTime.UtcNow;
        }
    }

    /// <summary>记录本设备按顺序处理样本时的累计失败、连续失败和最近脱敏摘要。</summary>
    public void RecordProcessingFailure(ProcessingFailureSummary summary)
    {
        lock (_syncRoot)
        {
            TotalProcessingFailures++;
            ConsecutiveProcessingFailures++;
            LastProcessingFailure = summary;
            _processingFailures.Enqueue(summary);
            while (_processingFailures.Count > _recentProcessingFailureCapacity)
                _processingFailures.Dequeue();
        }
    }

    /// <summary>单读取器完成一个无异常样本后复位设备连续处理失败数。</summary>
    public void MarkProcessingSuccess()
    {
        lock (_syncRoot)
            ConsecutiveProcessingFailures = 0;
    }

    /// <summary>
    /// 记录设备连接失败及其原因，供重连策略判断。
    /// </summary>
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

    /// <summary>
    /// 记录点位读取成功和最近采集时间，并更新成功率统计。
    /// </summary>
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

    /// <summary>
    /// 根据批量读取结果更新设备的成功、失败计数和最近采集信息。
    /// </summary>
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

    /// <summary>
    /// 记录点位读取失败及其错误原因，供诊断和重连策略使用。
    /// </summary>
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

    /// <summary>
    /// 重置用于计算近期采集失败率的统计窗口。
    /// </summary>
    public void ResetReadFailureWindow()
    {
        lock (_syncRoot)
        {
            _readResults.Clear();
            ReadFailureRatePercent = 0;
            ConsecutiveReadFailures = 0;
        }
    }

    /// <summary>
    /// 根据失败率窗口和配置阈值判断设备是否需要触发重连。
    /// </summary>
    public bool ShouldReconnectByFailureRate(int windowSize, double thresholdPercent)
    {
        lock (_syncRoot)
        {
            if (_readResults.Count < windowSize)
                return false;

            return ReadFailureRatePercent >= thresholdPercent;
        }
    }

    /// <summary>
    /// 将可变运行状态转换为供查询和展示使用的只读快照。
    /// </summary>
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
                IsConnected = IsConnected,
                CollectionStopped = CollectionStopped,
                ProcessingDrained = ProcessingDrained,
                SessionReleased = SessionReleased,
                PhysicalConnectionState = PhysicalConnectionState,
                FailureDetails = FailureDetails.ToArray(),
                TotalProcessingFailures = TotalProcessingFailures,
                ConsecutiveProcessingFailures = ConsecutiveProcessingFailures,
                LastProcessingFailure = LastProcessingFailure,
                RecentProcessingFailures = _processingFailures.ToArray()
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
