using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Abstractions.Rules;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Configuration;
using EdgeGateway.Application.Devices.Runtime;
using EdgeGateway.Application.Sending;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Modbus;
using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EdgeGateway.Application.Collection;

/// <summary>
/// 采集服务，负责调度所有设备的采集任务并维护实时快照。
/// </summary>
public class DataCollectionService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ICollectionStrategyRegistry _strategyRegistry;
    private readonly DataSendService _sendService;
    private readonly IRuleEngine _ruleEngine;
    private readonly DeviceRuntimeStateStore _runtimeStateStore;
    private readonly ILogger<DataCollectionService> _logger;
    private readonly GatewayOptions _options;
    private readonly TimeProvider _time;
    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    private readonly ConcurrentDictionary<int, CancellationTokenSource> _deviceTasks = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<bool>> _deviceStopSignals = new();
    // 点位配置可以在采集任务运行期间热替换，不需要重建设备连接。
    private readonly ConcurrentDictionary<int, IReadOnlyList<DataPoint>> _deviceDataPoints = new();
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _deviceDataPointRefreshLocks = new();
    private readonly ConcurrentDictionary<int, TimestampedData> _dataSnapshot = new();
    // 页面展示最近一次采样结果（包含被规则拒绝的值）；下发仍只使用 _dataSnapshot 中的有效快照。
    private readonly ConcurrentDictionary<int, TimestampedData> _latestObservedSnapshot = new();
    private readonly ConcurrentDictionary<string, int> _tagIndex = new();

    private readonly int _aggregateWindowMs;
    private readonly TimeSpan _dataExpiration;
    private CancellationToken _applicationCancellationToken;
    private CancellationTokenSource? _aggregatorCts;
    private Task? _aggregatorTask;

    public DataCollectionService(
        IServiceProvider serviceProvider,
        ICollectionStrategyRegistry strategyRegistry,
        DataSendService sendService,
        IRuleEngine ruleEngine,
        DeviceRuntimeStateStore runtimeStateStore,
        ILogger<DataCollectionService> logger,
        IOptions<GatewayOptions> options, TimeProvider? timeProvider = null)
    {
        _serviceProvider = serviceProvider;
        _strategyRegistry = strategyRegistry;
        _sendService = sendService;
        _ruleEngine = ruleEngine;
        _runtimeStateStore = runtimeStateStore;
        _logger = logger;
        _options = options.Value;
        _time = timeProvider ?? TimeProvider.System;

        _aggregateWindowMs = _options.Collection.AggregateWindowMs;
        _dataExpiration = TimeSpan.FromSeconds(_options.Collection.DataExpirationSeconds);

        _ruleEngine.SetDataSnapshotGetter(GetSnapshotValue);
    }

    public RuntimeDeviceSnapshot GetDeviceRuntimeStatus(int deviceId)
    {
        return _runtimeStateStore.GetSnapshot(deviceId);
    }

    public Dictionary<int, RuntimeDeviceSnapshot> GetAllDeviceRuntimeStatuses()
    {
        return _runtimeStateStore.GetAllSnapshots();
    }

    public bool IsDeviceCollecting(int deviceId) => _deviceTasks.ContainsKey(deviceId);

    private IReadOnlyList<DataPoint> GetEnabledDataPoints(int deviceId)
    {
        return _deviceDataPoints.TryGetValue(deviceId, out var dataPoints)
            ? dataPoints
            : Array.Empty<DataPoint>();
    }

    private object? GetSnapshotValue(string tag)
    {
        // 按 Tag 读取快照时，先通过索引定位数据点，再校验是否过期。
        if (_tagIndex.TryGetValue(tag, out var dataPointId) &&
            _dataSnapshot.TryGetValue(dataPointId, out var snapshotData))
        {
            if (snapshotData.IsExpired(_dataExpiration, UtcNow))
                return null;

            return snapshotData.Data.Value;
        }

        return null;
    }

    public Task StartAggregatorAsync(CancellationToken cancellationToken)
    {
        _aggregatorCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _aggregatorTask = Task.Run(async () =>
        {
            try
            {
                // 聚合器按固定时间窗批量下发最新快照，避免每个采样点都立即触发发送。
                while (!_aggregatorCts.Token.IsCancellationRequested)
                {
                    await Task.Delay(_aggregateWindowMs, _aggregatorCts.Token);
                    await FlushSnapshotAsync(_aggregatorCts.Token);
                }
            }
            catch (OperationCanceledException)
            {
                _logger.LogDebug("数据聚合器已停止");
            }
        }, _aggregatorCts.Token);

        _logger.LogInformation("数据聚合器已启动，窗口间隔：{WindowMs}ms", _aggregateWindowMs);
        return Task.CompletedTask;
    }

    private async Task FlushSnapshotAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_dataSnapshot.IsEmpty)
                return;

            // 发送阶段直接读取当前快照，确保一个窗口内每个点只保留最后一次有效值。
            var dataToSend = _dataSnapshot.Values.Select(ProjectSnapshot).ToList();

            await _sendService.DispatchAsync(dataToSend, cancellationToken);
            _logger.LogDebug("数据聚合推送：{Total} 个数据点", _dataSnapshot.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "数据聚合推送失败");
        }
    }

    public List<CollectedData> GetDeviceSnapshotData(int deviceId) =>
        _dataSnapshot.Values.Where(x => x.Data.DeviceId == deviceId).Select(ProjectSnapshot).ToList();

    /// <summary>
    /// 获取页面实时展示数据。该结果包含最近一次采样的质量结果；被规则拒绝时值为 null、质量为 Rejected，
    /// 而不会污染用于通道下发的有效快照。
    /// </summary>
    public List<CollectedData> GetDeviceRealtimeData(int deviceId) =>
        _latestObservedSnapshot.Values.Where(x => x.Data.DeviceId == deviceId).Select(ProjectSnapshot).ToList();

    private CollectedData ProjectSnapshot(TimestampedData snapshot)
    {
        var data = CloneCollectedData(snapshot.Data);
        if (data.Quality is DataQuality.Good or DataQuality.Uncertain && UtcNow - data.Timestamp > _dataExpiration)
        {
            data.Value = null;
            data.Quality = DataQuality.Bad;
            data.ErrorMessage = "采样已过期，请检查设备连接和采集状态";
        }
        return data;
    }

    private void InvalidateDeviceReadings(int deviceId, string error)
    {
        foreach (var point in GetEnabledDataPoints(deviceId))
        {
            var data = new CollectedData { DataPointId = point.Id, DeviceId = deviceId, Tag = point.Tag, DataPointName = point.Name,
                DeviceName = point.Device?.Code ?? "", Unit = point.Unit, Value = null, Quality = DataQuality.Bad,
                Timestamp = UtcNow, ErrorMessage = error };
            SetLatestObservedSnapshot(data);
            _dataSnapshot[point.Id] = new TimestampedData { Data = CloneCollectedData(data), LastUpdateTime = DateTime.MinValue };
        }
    }

    public Task OverrideDataPointValueAsync(DataPoint dataPoint, object? value, string deviceCode, DataQuality? quality = null)
    {
        var collectedData = new CollectedData
        {
            DataPointId = dataPoint.Id,
            Tag = dataPoint.Tag,
            DataPointName = dataPoint.Name,
            DeviceId = dataPoint.DeviceId,
            DeviceName = deviceCode,
            Value = value,
            Unit = dataPoint.Unit,
            Quality = quality ?? (value != null ? DataQuality.Good : DataQuality.Bad),
            Timestamp = UtcNow
        };

        return SetDataSnapshotAsync(collectedData, replaceExisting: true);
    }

    public async Task StartAllAsync(CancellationToken cancellationToken)
    {
        _applicationCancellationToken = cancellationToken;
        using var scope = _serviceProvider.CreateScope();
        var deviceRepo = scope.ServiceProvider.GetRequiredService<IDeviceRepository>();

        var devices = (await deviceRepo.GetEnabledAsync()).ToList();
        _logger.LogInformation("共发现 {Count} 台启用设备，开始启动采集任务", devices.Count);

        await StartAggregatorAsync(cancellationToken);

        foreach (var device in devices)
            StartDeviceTask(device, GetDeviceTaskCancellationToken(cancellationToken));
    }

    private CancellationToken GetDeviceTaskCancellationToken(CancellationToken fallbackToken)
    {
        return _applicationCancellationToken.CanBeCanceled
            ? _applicationCancellationToken
            : fallbackToken;
    }

    private static int NormalizeRetryCount(Device device) => Math.Max(1, device.ReconnectRetryCount);

    private static int NormalizeRetryDelayMs(Device device) => Math.Max(100, device.ReconnectRetryDelayMs);

    private static int NormalizeReconnectIntervalMs(Device device) => Math.Max(500, device.ReconnectIntervalMs);

    private static int NormalizeReadFailureThreshold(Device device) => Math.Max(1, device.MaxConsecutiveReadFailures);

    private static int NormalizeReadFailureWindowSize(Device device) => Math.Max(3, device.ReadFailureWindowSize);

    private static double NormalizeReadFailureRateThreshold(Device device)
    {
        return Math.Clamp(device.ReadFailureRateThresholdPercent, 1, 100);
    }

    private async Task<bool> TryConnectWithRetryAsync(
        ICollectionStrategy strategy,
        Device device,
        RuntimeDeviceState state,
        int reconnectRound,
        CancellationToken cancellationToken)
    {
        var retryCount = NormalizeRetryCount(device);
        var retryDelayMs = NormalizeRetryDelayMs(device);

        state.CurrentReconnectRound = reconnectRound;
        state.CurrentReconnectAttempt = 0;

        for (var attempt = 1; attempt <= retryCount && !cancellationToken.IsCancellationRequested; attempt++)
        {
            state.CurrentReconnectAttempt = attempt;
            state.SetStatus(
                DeviceRuntimeStatus.Reconnecting,
                $"第 {reconnectRound} 轮重连，第 {attempt}/{retryCount} 次连接中");

            try
            {
                await strategy.ConnectAsync(device, cancellationToken);
                state.MarkConnected();

                _logger.LogInformation(
                    "设备 [{DeviceName}] 连接成功，第 {Attempt}/{RetryCount} 次尝试",
                    device.Name,
                    attempt,
                    retryCount);
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                state.MarkConnectFailure(ex.Message);
                InvalidateDeviceReadings(device.Id, ex.Message);

                _logger.LogWarning(
                    ex,
                    "设备 [{DeviceName}] 连接失败，第 {Attempt}/{RetryCount} 次尝试",
                    device.Name,
                    attempt,
                    retryCount);

                if (attempt < retryCount)
                    await Task.Delay(retryDelayMs, cancellationToken);
            }
        }

        return false;
    }

    private void StartDeviceTask(Device device, CancellationToken parentToken)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
        if (_deviceTasks.TryGetValue(device.Id, out var previousCts))
            previousCts.Cancel();
        _deviceTasks[device.Id] = cts;

        var stopSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _deviceStopSignals[device.Id] = stopSignal;

        var state = _runtimeStateStore.GetOrAddState(device.Id, device.Name);
        _deviceDataPoints[device.Id] = device.DataPoints
            .Where(dp => dp.IsEnabled)
            .ToList();

        var runTask = Task.Run(async () =>
        {
            _logger.LogInformation(
                "设备 [{DeviceName}] 采集任务启动，协议：{Protocol}，周期：{Interval}ms",
                device.Name,
                device.Protocol,
                device.PollingIntervalMs);

            var strategy = _strategyRegistry.Resolve(device.Protocol, device.Id);

            var reconnectIntervalMs = NormalizeReconnectIntervalMs(device);
            var readFailureThreshold = NormalizeReadFailureThreshold(device);
            var readFailureWindowSize = NormalizeReadFailureWindowSize(device);
            var readFailureRateThreshold = NormalizeReadFailureRateThreshold(device);
            var reconnectRound = 0;

            try
            {
                while (!cts.Token.IsCancellationRequested)
                {
                    var enabledPoints = GetEnabledDataPoints(device.Id);
                    if (enabledPoints.Count == 0)
                    {
                        state.SetStatus(DeviceRuntimeStatus.Warning, "未配置启用的数据点");
                        await Task.Delay(Math.Max(500, device.PollingIntervalMs), cts.Token);
                        continue;
                    }

                    reconnectRound++;
                    // 每一轮先完成连接，成功后再进入稳定采集循环；失败则按设备策略等待重连。
                    var connected = await TryConnectWithRetryAsync(strategy, device, state, reconnectRound, cts.Token);
                    if (!connected)
                    {
                        if (!device.ReconnectEnabled)
                        {
                            state.SetStatus(DeviceRuntimeStatus.Error, "连接失败，且已禁用自动重连");
                            _logger.LogWarning("设备 [{DeviceName}] 连接失败且未启用重连，采集任务结束", device.Name);
                            break;
                        }

                        state.SetStatus(
                            DeviceRuntimeStatus.Reconnecting,
                            $"本轮连接失败，{reconnectIntervalMs}ms 后继续下一轮重连");

                        _logger.LogWarning(
                            "设备 [{DeviceName}] 当前重连轮次失败，{ReconnectIntervalMs}ms 后继续重连",
                            device.Name,
                            reconnectIntervalMs);

                        await Task.Delay(reconnectIntervalMs, cts.Token);
                        continue;
                    }

                    var consecutiveReadFailures = 0;
                    state.ResetReadFailureWindow();

                    bool HandleReadFailure(Exception error)
                    {
                        consecutiveReadFailures++;
                        InvalidateDeviceReadings(device.Id, error.Message);
                        state.MarkReadFailure(error.Message, consecutiveReadFailures);

                        _logger.LogError(
                            error,
                            "设备 [{DeviceName}] 读取失败，第 {FailureCount}/{FailureThreshold} 次连续失败",
                            device.Name,
                            consecutiveReadFailures,
                            readFailureThreshold);

                        if (!strategy.IsConnected || consecutiveReadFailures >= readFailureThreshold)
                        {
                            state.SetStatus(
                                DeviceRuntimeStatus.Reconnecting,
                                !strategy.IsConnected ? "设备连接已断开，准备重连" : $"连续读取失败达到阈值 {readFailureThreshold}，准备重连");

                            _logger.LogWarning("设备 [{DeviceName}] 读取失败达到阈值，准备重连", device.Name);
                            return true;
                        }

                        if (state.ShouldReconnectByFailureRate(readFailureWindowSize, readFailureRateThreshold))
                        {
                            state.SetStatus(
                                DeviceRuntimeStatus.Reconnecting,
                                $"读取失败比例达到 {state.ReadFailureRatePercent:F0}% ，准备重连");

                            _logger.LogWarning(
                                "设备 [{DeviceName}] 读取失败比例达到阈值，当前失败率：{FailureRate:F2}%",
                                device.Name,
                                state.ReadFailureRatePercent);
                            return true;
                        }

                        return false;
                    }

                    try
                    {
                        while (!cts.Token.IsCancellationRequested)
                        {
                            var cycleStart = UtcNow;
                            var currentPoints = GetEnabledDataPoints(device.Id);

                            // 点位配置热更新后，从下一轮读取开始使用新快照；
                            // 不停止当前策略，因此现有 TCP 连接继续复用。
                            if (currentPoints.Count == 0)
                            {
                                state.SetStatus(DeviceRuntimeStatus.Warning, "未配置启用的数据点");
                                await Task.Delay(Math.Max(500, device.PollingIntervalMs), cts.Token);
                                continue;
                            }

                            CancellationTokenSource? readTimeoutCts = null;
                            try
                            {
                                // 采集策略内部负责协议读写，本层只接收结果并写入统一快照。
                                var readPoints = currentPoints.ToList();
                                var readTimeoutMs = await _ruleEngine.GetReadTimeoutMsAsync(
                                    device.Id,
                                    readPoints.Select(point => point.Id).ToArray());
                                readTimeoutCts = readTimeoutMs.HasValue
                                    ? CancellationTokenSource.CreateLinkedTokenSource(cts.Token)
                                    : null;
                                if (readTimeoutCts != null)
                                    readTimeoutCts.CancelAfter(readTimeoutMs!.Value);

                                var readCancellationToken = readTimeoutCts?.Token ?? cts.Token;
                                await strategy.ReadAsync(
                                    readPoints,
                                    collectedData =>
                                    {
                                        collectedData.ReadBatchSize = readPoints.Count;
                                        SetDataSnapshot(collectedData);
                                    },
                                    readCancellationToken);
                                consecutiveReadFailures = 0;
                                state.MarkReadSuccess();
                            }
                            catch (OperationCanceledException ex)
                                when (!cts.Token.IsCancellationRequested && readTimeoutCts?.IsCancellationRequested == true)
                            {
                                if (HandleReadFailure(new TimeoutException("规则配置的读取超时", ex)))
                                    break;
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (Exception ex)
                            {
                                if (HandleReadFailure(ex))
                                    break;
                            }
                            finally
                            {
                                readTimeoutCts?.Dispose();
                            }

                            var elapsed = (UtcNow - cycleStart).TotalMilliseconds;
                            var waitMs = Math.Max(0, device.PollingIntervalMs - elapsed);
                            await Task.Delay((int)waitMs, cts.Token);
                        }
                    }
                    finally
                    {
                        state.MarkDisconnected();
                        await strategy.DisconnectAsync();
                    }

                    if (!device.ReconnectEnabled || cts.Token.IsCancellationRequested)
                        break;

                    state.SetStatus(
                        DeviceRuntimeStatus.Reconnecting,
                        $"等待 {reconnectIntervalMs}ms 后开始下一轮重连");

                    _logger.LogInformation(
                        "设备 [{DeviceName}] 将在 {ReconnectIntervalMs}ms 后发起下一轮重连",
                        device.Name,
                        reconnectIntervalMs);
                    await Task.Delay(reconnectIntervalMs, cts.Token);
                }
            }
            catch (OperationCanceledException)
            {
                state.SetStatus(DeviceRuntimeStatus.Stopped, "采集任务已停止");
                _logger.LogInformation("设备 [{DeviceName}] 采集任务已取消", device.Name);
            }
            finally
            {
                state.MarkDisconnected();
                await strategy.DisconnectAsync();
                _logger.LogInformation("设备 [{DeviceName}] 连接已断开", device.Name);
                if (_deviceTasks.TryGetValue(device.Id, out var current) && ReferenceEquals(current, cts))
                {
                    _deviceTasks.TryRemove(device.Id, out _);
                    cts.Dispose();
                }
            }
        }, cts.Token);

        // 记录整个采集任务（包括 finally 中的 DisconnectAsync）何时真正结束。
        _ = runTask.ContinueWith(
            _ => stopSignal.TrySetResult(true),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public void StopDevice(int deviceId)
    {
        if (_deviceTasks.TryRemove(deviceId, out var cts))
        {
            cts.Cancel();
            ClearDeviceSnapshotData(deviceId);
        }

        _runtimeStateStore.MarkStopped(deviceId, "Device stopped");
        _logger.LogInformation("设备 ID [{DeviceId}] 采集任务已停止", deviceId);
        _deviceDataPoints.TryRemove(deviceId, out _);
    }

    /// <summary>
    /// 请求停止并等待旧采集任务完成断开连接，供配置热重载使用。
    /// </summary>
    public async Task StopDeviceAsync(int deviceId)
    {
        StopDevice(deviceId);

        if (_deviceStopSignals.TryGetValue(deviceId, out var stopSignal))
            await stopSignal.Task;
    }

    public void StopAll()
    {
        foreach (var cts in _deviceTasks.Values)
            cts.Cancel();

        _deviceTasks.Clear();

        _runtimeStateStore.MarkAllStopped("All collection tasks stopped");
        _logger.LogInformation("所有采集任务已停止");
    }

    public async Task ReloadDeviceAsync(int deviceId, CancellationToken cancellationToken)
    {
        await StopDeviceAsync(deviceId);

        using var scope = _serviceProvider.CreateScope();
        var deviceRepo = scope.ServiceProvider.GetRequiredService<IDeviceRepository>();
        var device = await deviceRepo.GetByIdAsync(deviceId);

        if (device == null || !device.IsEnabled)
        {
            _runtimeStateStore.MarkStopped(deviceId, "Device is disabled or missing");
            _logger.LogInformation("设备 ID={DeviceId} 未启用或不存在，跳过重新加载", deviceId);
            return;
        }

        StartDeviceTask(device, GetDeviceTaskCancellationToken(cancellationToken));
        _logger.LogInformation("设备 ID={DeviceId} 配置已重新加载", deviceId);
    }

    /// <summary>
    /// 热刷新设备的数据点配置，保持已有的协议连接和采集任务不变。
    /// </summary>
    public async Task RefreshDeviceDataPointsAsync(int deviceId, CancellationToken cancellationToken = default)
    {
        var refreshLock = _deviceDataPointRefreshLocks.GetOrAdd(deviceId, _ => new SemaphoreSlim(1, 1));
        await refreshLock.WaitAsync(cancellationToken);
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var deviceRepo = scope.ServiceProvider.GetRequiredService<IDeviceRepository>();
            var device = await deviceRepo.GetByIdAsync(deviceId);

            if (device == null)
            {
                _deviceDataPoints.TryRemove(deviceId, out _);
                ClearDeviceSnapshotData(deviceId);
                return;
            }

            var enabledPoints = device.DataPoints
                .Where(dp => dp.IsEnabled)
                .ToList();
            ReconcileDeviceDataPoints(deviceId, enabledPoints);
            _deviceDataPoints[deviceId] = enabledPoints;

            if (device.IsEnabled && !IsDeviceCollecting(deviceId))
                StartDeviceTask(device, GetDeviceTaskCancellationToken(cancellationToken));

            _logger.LogInformation(
                "设备 ID={DeviceId} 数据点配置已热刷新，启用点位数：{Count}，保持现有连接",
                deviceId,
                enabledPoints.Count);
        }
        finally
        {
            refreshLock.Release();
        }
    }

    public async Task StopAggregatorAsync()
    {
        if (_aggregatorCts != null)
        {
            await _aggregatorCts.CancelAsync();
            _aggregatorCts.Dispose();

            if (_aggregatorTask != null)
            {
                try
                {
                    await _aggregatorTask;
                }
                catch (OperationCanceledException)
                {
                }
            }

            _logger.LogInformation("数据聚合器已停止");
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await FlushSnapshotAsync(cts.Token);
        _logger.LogInformation("快照已刷新");
    }

    public async Task StartDeviceTaskByIdAsync(int deviceId)
    {
        if (_deviceTasks.TryRemove(deviceId, out var existingCts))
        {
            await existingCts.CancelAsync();
            ClearDeviceSnapshotData(deviceId);
            _logger.LogInformation("设备 ID [{DeviceId}] 原有采集任务已停止，准备重启", deviceId);
        }

        using var scope = _serviceProvider.CreateScope();
        var deviceRepo = scope.ServiceProvider.GetRequiredService<IDeviceRepository>();
        var device = await deviceRepo.GetByIdAsync(deviceId);

        if (device == null || !device.IsEnabled)
        {
            _runtimeStateStore.MarkStopped(deviceId, "Device is missing or disabled");
            _logger.LogWarning("设备 ID [{DeviceId}] 不存在或未启用，无法启动采集", deviceId);
            return;
        }

        StartDeviceTask(device, CancellationToken.None);
    }

    private void ClearDeviceSnapshotData(int deviceId)
    {
        var keysToRemove = _dataSnapshot
            .Where(kvp => kvp.Value.Data.DeviceId == deviceId)
            .Select(kvp => kvp.Key)
            .ToList();

        foreach (var key in keysToRemove)
            _dataSnapshot.TryRemove(key, out _);

        var observedKeysToRemove = _latestObservedSnapshot
            .Where(kvp => kvp.Value.Data.DeviceId == deviceId)
            .Select(kvp => kvp.Key)
            .ToList();

        foreach (var key in observedKeysToRemove)
            _latestObservedSnapshot.TryRemove(key, out _);

        _logger.LogDebug("设备 ID={DeviceId} 的快照数据已清理，移除 {Count} 个数据点", deviceId, keysToRemove.Count);

        var tagKeysToRemove = _tagIndex
            .Where(kvp => !_dataSnapshot.ContainsKey(kvp.Value))
            .Select(kvp => kvp.Key)
            .ToList();

        foreach (var tagKey in tagKeysToRemove)
            _tagIndex.TryRemove(tagKey, out _);
    }

    private void ReconcileDeviceDataPoints(int deviceId, IReadOnlyList<DataPoint> currentPoints)
    {
        if (!_deviceDataPoints.TryGetValue(deviceId, out var previousPoints))
            return;

        var currentById = currentPoints.ToDictionary(point => point.Id);
        foreach (var previous in previousPoints)
        {
            if (!currentById.TryGetValue(previous.Id, out var current) || HasSamplingConfigurationChanged(previous, current))
                RemoveDataPointSnapshot(previous.Id);
        }
    }

    private static bool HasSamplingConfigurationChanged(DataPoint previous, DataPoint current) =>
        !string.Equals(previous.Tag, current.Tag, StringComparison.Ordinal) ||
        !string.Equals(previous.Address, current.Address, StringComparison.Ordinal) ||
        previous.DataType != current.DataType ||
        previous.RegisterLength != current.RegisterLength ||
        previous.ModbusSlaveId != current.ModbusSlaveId ||
        previous.ModbusByteOrder != current.ModbusByteOrder ||
        previous.Scale != current.Scale || previous.Offset != current.Offset ||
        !string.Equals(previous.Unit, current.Unit, StringComparison.Ordinal);

    private void RemoveDataPointSnapshot(int dataPointId)
    {
        _dataSnapshot.TryRemove(dataPointId, out _);
        _latestObservedSnapshot.TryRemove(dataPointId, out _);

        foreach (var tag in _tagIndex.Where(pair => pair.Value == dataPointId).Select(pair => pair.Key).ToList())
            _tagIndex.TryRemove(tag, out _);
    }

    private async Task SetDataSnapshotAsync(CollectedData collectedData, bool replaceExisting = false)
    {
        if (collectedData.Quality != DataQuality.Good || collectedData.Value == null)
        {
            SetLatestObservedSnapshot(collectedData);
            _dataSnapshot[collectedData.DataPointId] = new TimestampedData { Data = CloneCollectedData(collectedData), LastUpdateTime = DateTime.MinValue };
            return;
        }
        var observedData = CloneCollectedData(collectedData);

        if (!replaceExisting || collectedData.Quality == DataQuality.Good)
        {
            try
            {
                // 数据点先经过规则引擎处理。
                var ruleResult = await _ruleEngine.ExecuteRulesAsync(collectedData, CancellationToken.None);

                if (ruleResult.ShouldReject)
                {
                    // 拒绝只阻止下发，页面保留该点位的质量状态，但不展示未经允许使用的值。
                    observedData.Value = null;
                    observedData.Quality = ruleResult.Quality;
                    observedData.ErrorMessage = ruleResult.ErrorMessage;
                    SetLatestObservedSnapshot(observedData);
                    _logger.LogDebug("数据点 {Tag} 被规则拒绝：{Error}", collectedData.Tag, ruleResult.ErrorMessage);
                    return;
                }

                if (ruleResult.Value != null)
                    collectedData.Value = ruleResult.Value;

                collectedData.ErrorMessage = ruleResult.ErrorMessage;
                // 规则只处理值和规则结果质量；采集本身已经标记为 Bad/Uncertain 时，
                // 不能因为规则执行成功就把原始质量提升为 Good。
                if (collectedData.Quality == DataQuality.Good)
                    collectedData.Quality = ruleResult.Quality;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "规则执行失败，数据点：{Tag}", collectedData.Tag);
            }
        }

        SetLatestObservedSnapshot(collectedData);

        _tagIndex[collectedData.Tag] = collectedData.DataPointId;

        // 用整个快照替换，避免读取线程观察到一半更新的时间和数值。
        _dataSnapshot[collectedData.DataPointId] = new TimestampedData { Data = CloneCollectedData(collectedData), LastUpdateTime = UtcNow };
    }

    private void SetLatestObservedSnapshot(CollectedData collectedData)
    {
        _latestObservedSnapshot[collectedData.DataPointId] = new TimestampedData
        {
            Data = CloneCollectedData(collectedData),
            LastUpdateTime = collectedData.Value != null ? UtcNow : DateTime.MinValue
        };
    }

    private static CollectedData CloneCollectedData(CollectedData data) => new()
    {
        Tag = data.Tag,
        DataPointName = data.DataPointName,
        DataPointId = data.DataPointId,
        DeviceId = data.DeviceId,
        DeviceName = data.DeviceName,
        Value = data.Value,
        RawValue = data.RawValue,
        RawRegisters = data.RawRegisters?.ToArray(),
        ErrorMessage = data.ErrorMessage,
        Unit = data.Unit,
        Quality = data.Quality,
        Timestamp = data.Timestamp,
        ReadBatchSize = data.ReadBatchSize
    };

    private void SetDataSnapshot(CollectedData collectedData)
    {
        SetDataSnapshotAsync(collectedData).ConfigureAwait(false).GetAwaiter().GetResult();
    }

}
