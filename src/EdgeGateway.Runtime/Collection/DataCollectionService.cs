// 业务说明：本运行时模块负责设备采集、数据处理与实时快照的调度和状态维护，协调异步任务并保证配置变更与设备生命周期一致。
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Common.Concurrency;
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Abstractions.Rules;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Configuration;
using EdgeGateway.Application.Diagnostics;
using EdgeGateway.Application.Devices.Runtime;
using EdgeGateway.Application.Sending;
using EdgeGateway.Application.Sending.Models;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Modbus;
using EdgeGateway.Runtime.Collection.Processing;
using EdgeGateway.Runtime.Diagnostics;
using EdgeGateway.Runtime.Devices;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EdgeGateway.Runtime.Collection;

/// <summary>
/// 采集服务，负责调度所有设备的采集任务并维护实时快照。
/// </summary>
public class DataCollectionService : IDataCollectionRuntime
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ICollectionStrategyRegistry _strategyRegistry;
    private readonly DataSendService _sendService;
    private readonly IRuleEngine _ruleEngine;
    private readonly DataProcessingEngine _processingEngine;
    private readonly DeviceRuntimeStateStore _runtimeStateStore;
    private readonly ILogger<DataCollectionService> _logger;
    private readonly GatewayOptions _options;
    private readonly RawDataBus _rawDataBus;
    private readonly TimeProvider _time;
    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    private readonly ConcurrentDictionary<int, DeviceRuntime> _deviceTasks = new();
    private readonly ConcurrentDictionary<int, long> _processingFailureLogCounts = new();
    private readonly AsyncKeyedLock<int> _deviceLifecycleLocks = new();
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _deviceControlSerializers = new();
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _deviceMutationSerializers = new();
    private readonly HashSet<int> _closedControlAdmission = [];
    // 点位配置可以在采集任务运行期间热替换，不需要重建设备连接。
    private readonly ConcurrentDictionary<int, DeviceDataPointConfiguration> _deviceDataPoints = new();
    private readonly AsyncKeyedLock<int> _deviceDataPointRefreshLocks = new();
    private readonly SnapshotStore _snapshotStore = new();
    private readonly object _shutdownSync = new();
    private readonly SemaphoreSlim _aggregatorStopLock = new(1, 1);
    private TaskCompletionSource _controlWritesDrained = CompletedControlWrites();
    private int _activeControlWrites;
    private readonly Dictionary<int, int> _controlWritesByDevice = [];
    private readonly Dictionary<int, TaskCompletionSource> _deviceControlWritesDrained = [];
    private long _nextSessionVersion;
    private long _nextSampleSequence;
    private int _isStopping;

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
        _processingEngine = new DataProcessingEngine(ruleEngine);
        _runtimeStateStore = runtimeStateStore;
        _logger = logger;
        _options = options.Value;
        _time = timeProvider ?? TimeProvider.System;

        _rawDataBus = new RawDataBus(
            _options.Collection.RecentProcessingFailureCapacity,
            _options.Collection.ProcessingFailureMessageLimit);

        _aggregateWindowMs = _options.Collection.AggregateWindowMs;
        _dataExpiration = TimeSpan.FromSeconds(_options.Collection.DataExpirationSeconds);

        _ruleEngine.SetDataSnapshotGetter(GetSnapshotValue);
    }

    /// <summary>
    /// 读取指定设备当前的采集状态快照。
    /// </summary>
    public RuntimeDeviceSnapshot GetDeviceRuntimeStatus(int deviceId)
    {
        return _runtimeStateStore.GetSnapshot(deviceId);
    }

    /// <summary>
    /// 汇总所有设备当前的采集运行状态。
    /// </summary>
    public Dictionary<int, RuntimeDeviceSnapshot> GetAllDeviceRuntimeStatuses()
    {
        return _runtimeStateStore.GetAllSnapshots();
    }

    /// <summary>
    /// 判断指定设备是否正在执行采集任务。
    /// </summary>
    public bool IsDeviceCollecting(int deviceId) =>
        _deviceTasks.TryGetValue(deviceId, out var runtime) && !runtime.IsStopping;

    private DeviceDataPointConfiguration GetDeviceDataPointConfiguration(int deviceId) =>
        _deviceDataPoints.TryGetValue(deviceId, out var configuration)
            ? configuration
            : new DeviceDataPointConfiguration(0, Array.Empty<DataPoint>());

    private long ReplaceDeviceDataPoints(int deviceId, IReadOnlyList<DataPoint> dataPoints)
    {
        lock (_snapshotStore.SyncRoot)
        {
            var version = GetDeviceDataPointConfiguration(deviceId).Version + 1;
            _deviceDataPoints[deviceId] = new DeviceDataPointConfiguration(version, dataPoints.Select(CloneDataPointConfiguration).ToArray());
            return version;
        }
    }

    private object? GetSnapshotValue(string tag)
    {
        return _snapshotStore.GetValueByTag(tag, _dataExpiration, UtcNow);
    }

    /// <summary>
    /// 启动定时聚合任务，将采集样本按配置窗口汇总后送入处理流程。
    /// </summary>
    public Task StartAggregatorAsync(CancellationToken cancellationToken)
    {
        lock (_shutdownSync)
        {
            if (_isStopping != 0 || _aggregatorTask != null)
                return Task.CompletedTask;

            var aggregatorCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _aggregatorCts = aggregatorCancellation;
            _aggregatorTask = Task.Run(async () =>
            {
                try
                {
                    // 聚合器按固定时间窗批量下发最新快照，避免每个采样点都立即触发发送。
                    while (!aggregatorCancellation.Token.IsCancellationRequested)
                    {
                        await Task.Delay(_aggregateWindowMs, aggregatorCancellation.Token);
                        await FlushSnapshotAsync(aggregatorCancellation.Token);
                    }
                }
                catch (OperationCanceledException) when (aggregatorCancellation.IsCancellationRequested)
                {
                    _logger.LogDebug("数据聚合器已停止");
                }
                catch (Exception exception)
                {
                    _logger.LogError(exception, "数据聚合器异常退出");
                    throw;
                }
            }, CancellationToken.None);

            _logger.LogInformation("数据聚合器已启动，窗口间隔：{WindowMs}ms", _aggregateWindowMs);
        }
        return Task.CompletedTask;
    }

    private async Task<bool> FlushSnapshotAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_snapshotStore.IsEmpty)
                return true;

            // 发送阶段直接读取当前快照，确保一个窗口内每个点只保留最后一次有效值。
            var dataToSend = _snapshotStore.GetSendableSnapshots().Select(ProjectSnapshot).ToList();

            var outcomes = await _sendService.DispatchWithResultAsync(dataToSend, cancellationToken);
            var rejected = outcomes.FirstOrDefault(result => result.Status is IngressStatus.Rejected or IngressStatus.NotRunning);
            if (rejected is not null)
                throw new InvalidOperationException(rejected.Reason ?? "发送通道未接受聚合快照");
            _logger.LogDebug("数据聚合快照已排入发送路由：{Total} 个数据点", _snapshotStore.Count);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "数据聚合推送失败");
            return false;
        }
    }

    /// <summary>
    /// 读取指定设备当前可用于实时展示和发送的数据快照。
    /// </summary>
    public List<CollectedData> GetDeviceSnapshotData(int deviceId) =>
        _snapshotStore.GetDeviceSnapshots(deviceId).Select(ProjectSnapshot).ToList();

    /// <summary>
    /// 获取页面实时展示数据。该结果包含最近一次采样的质量结果；被规则拒绝时值为 null、质量为 Rejected，
    /// 而不会污染用于通道下发的有效快照。
    /// </summary>
    public List<CollectedData> GetDeviceRealtimeData(int deviceId) =>
        _snapshotStore.GetDeviceSnapshots(deviceId, includeRejected: true).Select(ProjectSnapshot).ToList();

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

    private void InvalidateDeviceReadings(DeviceRuntime runtime, long configurationVersion, string error)
    {
        var configuration = GetDeviceDataPointConfiguration(runtime.DeviceId);
        if (configuration.Version != configurationVersion)
            return;

        foreach (var point in configuration.Points)
        {
            var data = new CollectedData { DataPointId = point.Id, DeviceId = runtime.DeviceId, Tag = point.Tag, DataPointName = point.Name,
                DeviceName = point.Device?.Code ?? "", Unit = point.Unit, Value = null, Quality = DataQuality.Bad,
                Timestamp = UtcNow, ErrorMessage = error };
            var version = new SampleVersion(runtime.SessionVersion, configurationVersion, NextSampleSequence());
            TryPublishSnapshot(data, runtime, version, DateTime.MinValue);
        }
    }

    /// <summary>
    /// 为一个点位控制流程持有设备级关闭许可，直到写入及回读全部结束。
    /// </summary>
    public IDisposable BeginControlOperation(int deviceId)
    {
        lock (_shutdownSync)
        {
            if (_isStopping != 0 || _closedControlAdmission.Contains(deviceId))
                throw new InvalidOperationException("网关正在关闭，已拒绝新的点位控制命令。");
            EnterControlWriteLocked(deviceId);
            return new ControlOperationLease(this, deviceId);
        }
    }

    /// <summary>先登记控制操作，再取得每设备串行许可，保证同设备写入和回读不会相互穿插。</summary>
    public async ValueTask<IDisposable> AcquireControlOperationAsync(int deviceId, CancellationToken cancellationToken = default)
    {
        var serializer = _deviceControlSerializers.GetOrAdd(deviceId, static _ => new SemaphoreSlim(1, 1));
        var acquired = false;
        lock (_shutdownSync)
        {
            if (_isStopping != 0 || _closedControlAdmission.Contains(deviceId))
                throw new InvalidOperationException("设备控制入口已关闭，已拒绝新的点位控制命令。");
            EnterControlWriteLocked(deviceId);
        }

        try
        {
            await serializer.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;
            lock (_shutdownSync)
            {
                if (_isStopping != 0 || _closedControlAdmission.Contains(deviceId))
                    throw new InvalidOperationException("控制请求排队期间设备入口已关闭，已拒绝尚未开始的控制命令。");
            }

            return new ControlOperationLease(this, deviceId, serializer);
        }
        catch
        {
            if (acquired)
                serializer.Release();
            ReleaseControlOperation(deviceId);
            throw;
        }
    }

    /// <summary>关闭单设备控制入口并等待已受理写入、回读和快照更新结束。</summary>
    public ValueTask<IDisposable> BeginDeviceMutationAsync(int deviceId, CancellationToken cancellationToken = default) =>
        BeginDeviceMutationCoreAsync(deviceId, cancellationToken, allowShutdown: false);

    private bool IsOwnedMutationLease(IDisposable operation, int deviceId) =>
        operation is DeviceMutationLease lease && lease.IsOwnedBy(this, deviceId);

    private void ReleaseDeviceMutation(int deviceId, SemaphoreSlim serializer, bool reopenAdmission)
    {
        lock (_shutdownSync)
        {
            if (reopenAdmission && _isStopping == 0)
                _closedControlAdmission.Remove(deviceId);
        }
        serializer.Release();
    }

    private async ValueTask<IDisposable> BeginDeviceMutationCoreAsync(
        int deviceId,
        CancellationToken cancellationToken,
        bool allowShutdown)
    {
        var mutationSerializer = _deviceMutationSerializers.GetOrAdd(deviceId, static _ => new SemaphoreSlim(1, 1));
        await mutationSerializer.WaitAsync(cancellationToken).ConfigureAwait(false);
        Task controlsDrained;
        lock (_shutdownSync)
        {
            if (_isStopping != 0 && !allowShutdown)
            {
                mutationSerializer.Release();
                throw new InvalidOperationException("网关正在关闭，已拒绝设备配置变更。");
            }

            _closedControlAdmission.Add(deviceId);
            controlsDrained = _deviceControlWritesDrained.TryGetValue(deviceId, out var pending)
                ? pending.Task
                : Task.CompletedTask;
        }

        try
        {
            await controlsDrained.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            return new DeviceMutationLease(this, deviceId, mutationSerializer);
        }
        catch
        {
            lock (_shutdownSync)
            {
                // 超时表示设备资源仍被控制任务使用，保持入口关闭以防新会话与旧任务冲突。
                if (cancellationToken.IsCancellationRequested && _isStopping == 0)
                    _closedControlAdmission.Remove(deviceId);
            }
            mutationSerializer.Release();
            throw;
        }
    }

    /// <summary>按设备和点位覆盖运行时值；受理中的控制可在关闭屏障建立后提交最终回读。</summary>
    public Task OverrideDataPointValueAsync(
        DataPoint dataPoint,
        object? value,
        string deviceCode,
        DataQuality? quality = null,
        IDisposable? controlOperation = null) =>
        OverrideDataPointValueAsync(dataPoint, new CollectedData
        {
            Value = value,
            Quality = quality ?? (value is not null ? DataQuality.Good : DataQuality.Bad),
            Timestamp = UtcNow
        }, deviceCode, controlOperation);

    /// <summary>保存设备真实回读样本，不把网关接收时刻误写成 Modbus 采样时刻。</summary>
    public Task OverrideDataPointValueAsync(
        DataPoint dataPoint,
        CollectedData sample,
        string deviceCode,
        IDisposable? controlOperation = null)
    {
        DeviceRuntime? runtime;
        long configurationVersion;
        var controlLease = controlOperation as ControlOperationLease;
        var ownsAdmission = controlOperation is null;
        lock (_shutdownSync)
        {
            if (controlOperation is not null && (controlLease is null || !controlLease.IsOwnedBy(this, dataPoint.DeviceId)))
                throw new InvalidOperationException("点位控制回读使用了无效或不匹配的设备控制许可。");
            if (_isStopping != 0 && controlLease is null)
                throw new InvalidOperationException("网关正在关闭，已拒绝新的点位控制回读。");

            configurationVersion = GetDeviceDataPointConfiguration(dataPoint.DeviceId).Version;
            _deviceTasks.TryGetValue(dataPoint.DeviceId, out runtime);
            if (runtime?.IsStopping == true)
                throw new InvalidOperationException("设备采集会话正在停止，无法提交点位控制回读。");

            if (ownsAdmission)
                EnterControlWriteLocked(dataPoint.DeviceId);
        }

        var collectedData = new CollectedData
        {
            DataPointId = dataPoint.Id,
            Tag = dataPoint.Tag,
            DataPointName = dataPoint.Name,
            DeviceId = dataPoint.DeviceId,
            DeviceName = deviceCode,
            Value = sample.Value,
            RawValue = sample.RawValue,
            RawRegisters = sample.RawRegisters,
            ErrorMessage = sample.ErrorMessage,
            Unit = dataPoint.Unit,
            Quality = sample.Quality,
            Timestamp = sample.Timestamp
        };

        return CompleteControlWriteAsync(collectedData, runtime, configurationVersion, ownsAdmission ? dataPoint.DeviceId : null);
    }

    private async Task CompleteControlWriteAsync(CollectedData collectedData, DeviceRuntime? runtime, long configurationVersion, int? admittedDeviceId)
    {
        try
        {
            if (runtime is not null)
            {
                // 控制回读与轮询样本共用设备单读队列，保持同一设备内事件顺序并等待回读结果落入快照。
                await runtime.RawDataChannel.PublishAsync(
                    collectedData,
                    runtime.SessionVersion,
                    configurationVersion,
                    CancellationToken.None,
                    NextSampleSequence);
                return;
            }

            var version = new SampleVersion(0, configurationVersion, NextSampleSequence());
            await SetDataSnapshotAsync(collectedData, version, replaceExisting: true, configurationVersion: configurationVersion);
        }
        finally
        {
            lock (_shutdownSync)
            {
                if (admittedDeviceId.HasValue)
                    ExitControlWriteLocked(admittedDeviceId.Value);
            }
        }
    }

    private void EnterControlWriteLocked(int deviceId)
    {
        if (_activeControlWrites++ == 0)
            _controlWritesDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_controlWritesByDevice.TryGetValue(deviceId, out var count))
        {
            _controlWritesByDevice.Add(deviceId, 1);
            _deviceControlWritesDrained[deviceId] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        else
        {
            _controlWritesByDevice[deviceId] = count + 1;
        }
    }

    private void ExitControlWriteLocked(int deviceId)
    {
        if (_activeControlWrites <= 0 || !_controlWritesByDevice.TryGetValue(deviceId, out var deviceCount) || deviceCount <= 0)
            throw new InvalidOperationException("设备控制许可计数不平衡。");
        if (--_activeControlWrites == 0)
            _controlWritesDrained.TrySetResult();
        if (deviceCount == 1)
        {
            _controlWritesByDevice.Remove(deviceId);
            if (_deviceControlWritesDrained.Remove(deviceId, out var drained))
                drained.TrySetResult();
        }
        else
        {
            _controlWritesByDevice[deviceId] = deviceCount - 1;
        }
    }

    private void ReleaseControlOperation(int deviceId)
    {
        lock (_shutdownSync)
            ExitControlWriteLocked(deviceId);
    }

    private static string SanitizeShutdownFailure(string stage, Exception exception)
    {
        var message = Regex.Replace(exception.Message,
            "(?i)(password|token|authorization|secret|api[-_ ]?key)(\\s*[:=]\\s*)(?:bearer\\s+)?[^&\\s,;]+",
            "$1$2[已脱敏]");
        var summary = $"{stage}: {exception.GetType().Name}: {message}";
        return summary.Length <= 512 ? summary : summary[..512];
    }

    private sealed class ControlOperationLease(
        DataCollectionService owner,
        int deviceId,
        SemaphoreSlim? controlSerializer = null) : IDisposable
    {
        private DataCollectionService? _owner = owner;

        public bool IsOwnedBy(DataCollectionService candidate, int targetDeviceId) =>
            ReferenceEquals(Volatile.Read(ref _owner), candidate) && deviceId == targetDeviceId;

        public void Dispose()
        {
            var currentOwner = Interlocked.Exchange(ref _owner, null);
            if (currentOwner is null)
                return;
            controlSerializer?.Release();
            currentOwner.ReleaseControlOperation(deviceId);
        }
    }

    /// <summary>持有设备配置变更许可；运行时重载失败时可隔离控制入口，等待重新协调。</summary>
    private sealed class DeviceMutationLease(
        DataCollectionService owner,
        int deviceId,
        SemaphoreSlim mutationSerializer) : IDisposable
    {
        private DataCollectionService? _owner = owner;
        private int _quarantined;

        public bool IsOwnedBy(DataCollectionService candidate, int targetDeviceId) =>
            ReferenceEquals(Volatile.Read(ref _owner), candidate) && deviceId == targetDeviceId;

        public void Quarantine() => Interlocked.Exchange(ref _quarantined, 1);

        public void Dispose()
        {
            var currentOwner = Interlocked.Exchange(ref _owner, null);
            currentOwner?.ReleaseDeviceMutation(deviceId, mutationSerializer, reopenAdmission: Volatile.Read(ref _quarantined) == 0);
        }
    }

    /// <summary>
    /// 启动所有已启用设备的采集任务。
    /// </summary>
    public async Task StartAllAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _isStopping) != 0)
            throw new InvalidOperationException("网关关闭屏障已建立，不能启动设备采集。");

        _applicationCancellationToken = cancellationToken;
        using var scope = _serviceProvider.CreateScope();
        var deviceRepo = scope.ServiceProvider.GetRequiredService<IDeviceRepository>();

        var devices = (await deviceRepo.GetEnabledAsync()).ToList();
        _logger.LogInformation("共发现 {Count} 台启用设备，开始启动采集任务", devices.Count);

        await StartAggregatorAsync(cancellationToken);

        foreach (var device in devices)
            await StartDeviceTaskAsync(device, GetDeviceTaskCancellationToken(cancellationToken));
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
        DeviceRuntime runtime,
        long configurationVersion,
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
                InvalidateDeviceReadings(runtime, configurationVersion, ex.Message);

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

    private async Task StartDeviceTaskAsync(Device device, CancellationToken parentToken)
    {
        using var lifecycleLock = await _deviceLifecycleLocks.LockAsync(device.Id, parentToken);
        if (Volatile.Read(ref _isStopping) != 0)
            return;

        await StopDeviceRuntimeCoreAsync(device.Id, parentToken);

        var cts = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
        var runtime = new DeviceRuntime(device.Id, Interlocked.Increment(ref _nextSessionVersion), cts);
        var state = _runtimeStateStore.GetOrAddState(device.Id, device.Name);
        lock (_shutdownSync)
        {
            if (_isStopping != 0)
            {
                cts.Dispose();
                return;
            }

            ReplaceDeviceDataPoints(device.Id, device.DataPoints.Where(dp => dp.IsEnabled).ToList());
            runtime.RawDataChannel = _rawDataBus.CreateDeviceChannel(device.Id, async envelope =>
            {
                if (envelope.DeviceId != runtime.DeviceId || envelope.Version.SessionVersion != runtime.SessionVersion)
                    return;

                await SetDataSnapshotAsync(
                    envelope.Data,
                    envelope.Version,
                    runtime: runtime,
                    configurationVersion: envelope.Version.ConfigurationVersion,
                    cancellationToken: envelope.CancellationToken,
                    reportProcessingFailure: exception =>
                    {
                        envelope.ReportProcessingFailure(exception);
                        if (runtime.RawDataChannel.LastFailure is { } failure)
                            state.RecordProcessingFailure(failure);
                    });
                if (!envelope.HasProcessingFailure)
                    state.MarkProcessingSuccess();
            });
            _deviceTasks[device.Id] = runtime;
        }

        var runTask = Task.Run(async () =>
        {
            _logger.LogInformation(
                "设备 [{DeviceName}] 采集任务启动，协议：{Protocol}，周期：{Interval}ms",
                device.Name,
                device.Protocol,
                device.PollingIntervalMs);

            var protocolMetricTag = device.Protocol switch
            {
                CollectionProtocol.Simulator => "simulator",
                CollectionProtocol.Modbus => "modbus",
                CollectionProtocol.OpcUa => "opcua",
                CollectionProtocol.S7 => "s7",
                CollectionProtocol.Mqtt => "mqtt",
                _ => "unknown"
            };
            GatewayMetrics.DeviceStarted(protocolMetricTag);

            ICollectionStrategy? strategy = null;

            try
            {
                strategy = _strategyRegistry.Resolve(device);
                var subscriptionReader = strategy as ISubscriptionReader;
                var reconnectIntervalMs = NormalizeReconnectIntervalMs(device);
                var readFailureThreshold = NormalizeReadFailureThreshold(device);
                var readFailureWindowSize = NormalizeReadFailureWindowSize(device);
                var readFailureRateThreshold = NormalizeReadFailureRateThreshold(device);
                var reconnectRound = 0;

                while (!cts.Token.IsCancellationRequested)
                {
                    var connectionConfiguration = GetDeviceDataPointConfiguration(device.Id);
                    if (connectionConfiguration.Points.Count == 0)
                    {
                        state.SetStatus(DeviceRuntimeStatus.Warning, "未配置启用的数据点");
                        await Task.Delay(Math.Max(500, device.PollingIntervalMs), cts.Token);
                        continue;
                    }

                    reconnectRound++;
                    // 每一轮先完成连接，成功后再进入稳定采集循环；失败则按设备策略等待重连。
                    var connected = await TryConnectWithRetryAsync(
                        strategy, device, runtime, connectionConfiguration.Version, state, reconnectRound, cts.Token);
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

                    bool HandleReadFailure(Exception error, long configurationVersion)
                    {
                        consecutiveReadFailures++;
                        InvalidateDeviceReadings(runtime, configurationVersion, error.Message);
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
                            var readStartedTimestamp = Stopwatch.GetTimestamp();
                            var readConfiguration = GetDeviceDataPointConfiguration(device.Id);
                            var currentPoints = readConfiguration.Points;

                            // 点位配置热更新后，从下一轮读取开始使用新快照；
                            // 不停止当前策略，因此现有 TCP 连接继续复用。
                            if (currentPoints.Count == 0)
                            {
                                state.SetStatus(DeviceRuntimeStatus.Warning, "未配置启用的数据点");
                                await Task.Delay(Math.Max(500, device.PollingIntervalMs), cts.Token);
                                continue;
                            }

                            using var readActivity = GatewayMetrics.ActivitySource.StartActivity("gateway.collection.read");
                            readActivity?.SetTag("gateway.protocol", protocolMetricTag);
                            readActivity?.SetTag("gateway.collection.mode", subscriptionReader is null ? "poll" : "subscription");

                            CancellationTokenSource? readTimeoutCts = null;
                            try
                            {
                                // 所有采集统一走批量结果；扩展方法在迁移期适配旧回调驱动。
                                var readPoints = currentPoints.ToList();
                                var readTimeoutMs = subscriptionReader is null
                                    ? await _ruleEngine.GetReadTimeoutMsAsync(
                                        device.Id,
                                        readPoints.Select(point => point.Id).ToArray())
                                    : null;
                                readTimeoutCts = readTimeoutMs.HasValue
                                    ? CancellationTokenSource.CreateLinkedTokenSource(cts.Token)
                                    : null;
                                if (readTimeoutCts != null)
                                    readTimeoutCts.CancelAfter(readTimeoutMs!.Value);

                                var readCancellationToken = readTimeoutCts?.Token ?? cts.Token;
                                var receivedResult = subscriptionReader is not null
                                    ? await subscriptionReader.ReadUpdatesAsync(
                                        readPoints,
                                        TimeSpan.FromMilliseconds(Math.Max(500, device.PollingIntervalMs)),
                                        readCancellationToken)
                                    : await strategy.ReadBatchCompatibleAsync(readPoints, readCancellationToken);
                                if (subscriptionReader is not null && receivedResult.Values.Count == 0 && receivedResult.ConnectionHealthy)
                                    continue;

                                var result = CollectionResultIdentityValidator.Validate(
                                    receivedResult, readPoints, device.Code,
                                    requireCompleteBatch: subscriptionReader is null,
                                    out var rejectedSampleCount);
                                if (rejectedSampleCount > 0)
                                    _logger.LogWarning(
                                        "设备 [{DeviceName}] 本轮拒绝了 {RejectedCount} 个身份不匹配或重复的采样结果",
                                        device.Name, rejectedSampleCount);

                                var outcome = !result.ConnectionHealthy
                                    ? "unhealthy"
                                    : result.FailureCount == 0 ? "success" : "partial";
                                readActivity?.SetTag("gateway.collection.outcome", outcome);
                                readActivity?.SetTag("gateway.collection.requested_points", result.RequestedCount);
                                if (outcome is "unhealthy" or "partial")
                                    readActivity?.SetStatus(ActivityStatusCode.Error);

                                GatewayMetrics.RecordRead(
                                    protocolMetricTag,
                                    result,
                                    Stopwatch.GetElapsedTime(readStartedTimestamp));

                                foreach (var collectedData in result.Values)
                                    collectedData.ReadBatchSize = result.RequestedCount;
                                await runtime.RawDataChannel.EnqueueBatchAsync(
                                    result.Values,
                                    runtime.SessionVersion,
                                    readConfiguration.Version,
                                    cts.Token,
                                    TimeSpan.FromSeconds(2),
                                    NextSampleSequence);

                                if (!result.ConnectionHealthy)
                                {
                                    if (HandleReadFailure(new IOException("采集结果报告通信链路异常"), readConfiguration.Version))
                                        break;
                                }
                                else
                                {
                                    consecutiveReadFailures = 0;
                                    var firstError = result.Values.FirstOrDefault(value => value.Quality != DataQuality.Good)?.ErrorMessage;
                                    state.MarkReadBatchResult(
                                        result.SuccessCount,
                                        result.FailureCount,
                                        firstError,
                                        connectionHealthy: true);

                                    if (result.FailureCount > 0)
                                    {
                                        _logger.LogWarning(
                                            "设备 [{DeviceName}] 本轮部分采集失败：成功 {SuccessCount}/{RequestedCount}，耗时 {DurationMs:F1}ms",
                                            device.Name,
                                            result.SuccessCount,
                                            result.RequestedCount,
                                            result.Duration.TotalMilliseconds);
                                    }
                                }
                            }
                            catch (OperationCanceledException ex)
                                when (!cts.Token.IsCancellationRequested && readTimeoutCts?.IsCancellationRequested == true)
                            {
                                readActivity?.SetTag("error.type", "timeout");
                                readActivity?.SetStatus(ActivityStatusCode.Error, "Collection read timed out");
                                GatewayMetrics.RecordReadFailure(
                                    protocolMetricTag,
                                    currentPoints.Count,
                                    Stopwatch.GetElapsedTime(readStartedTimestamp),
                                    timedOut: true);
                                if (HandleReadFailure(new TimeoutException("规则配置的读取超时", ex), readConfiguration.Version))
                                    break;
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (RawDataAdmissionTimeoutException ex)
                            {
                                // 规则处理队列背压不计为设备通信故障；队列已明确报告未接受的样本数。
                                consecutiveReadFailures = 0;
                                _logger.LogWarning(ex, "设备 [{DeviceName}] 数据处理入口背压，已接受 {AcceptedCount}/{RequestedCount} 条样本",
                                    device.Name, ex.AcceptedCount, ex.RequestedCount);
                            }
                            catch (Exception ex)
                            {
                                readActivity?.SetTag("error.type", ex.GetType().Name);
                                readActivity?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
                                GatewayMetrics.RecordReadFailure(
                                    protocolMetricTag,
                                    currentPoints.Count,
                                    Stopwatch.GetElapsedTime(readStartedTimestamp),
                                    timedOut: false);
                                if (HandleReadFailure(ex, readConfiguration.Version))
                                    break;
                            }
                            finally
                            {
                                readTimeoutCts?.Dispose();
                            }

                            if (subscriptionReader is null)
                            {
                                var elapsed = (UtcNow - cycleStart).TotalMilliseconds;
                                var waitMs = Math.Max(0, device.PollingIntervalMs - elapsed);
                                await Task.Delay((int)waitMs, cts.Token);
                            }
                        }
                    }
                    finally
                    {
                        state.MarkDisconnected();
                        try
                        {
                            await strategy.DisconnectAsync();
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "设备 [{DeviceName}] 断开连接时发生错误", device.Name);
                        }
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
            catch (Exception ex)
            {
                state.SetStatus(DeviceRuntimeStatus.Error, $"采集任务异常：{ex.Message}");
                _logger.LogError(ex, "设备 [{DeviceName}] 采集任务异常退出", device.Name);
            }
            finally
            {
                var cleanupFailures = new List<(string Stage, Exception Error)>();
                var processingDrained = false;
                try
                {
                    await runtime.RawDataChannel.CompleteAsync(cancelPendingProcessing: !runtime.PreserveAcceptedSamples);
                    processingDrained = true;
                }
                catch (Exception ex)
                {
                    runtime.ProcessingFailure = ex;
                    cleanupFailures.Add(("原始数据排空", ex));
                    _logger.LogWarning(ex, "设备 [{DeviceName}] 原始数据队列关闭失败", device.Name);
                }

                var sessionReleased = strategy == null;
                var physicalConnectionState = strategy == null
                    ? PhysicalConnectionState.NotOwned
                    : PhysicalConnectionState.Unknown;
                var strategyReleaseFailed = false;
                if (strategy != null)
                {
                    try
                    {
                        await strategy.DisconnectAsync();
                        sessionReleased = true;
                    }
                    catch (Exception ex)
                    {
                        cleanupFailures.Add(("设备会话断开", ex));
                        _logger.LogWarning(ex, "设备 [{DeviceName}] 最终断开连接失败", device.Name);
                    }
                    finally
                    {
                        physicalConnectionState = strategy is IPhysicalConnectionStateProvider connectionStateProvider
                            ? connectionStateProvider.PhysicalConnectionState
                            : sessionReleased ? PhysicalConnectionState.Unknown : PhysicalConnectionState.Quarantined;
                    }

                    try
                    {
                        await _strategyRegistry.ReleaseAsync(device.Protocol, device.Id, strategy);
                    }
                    catch (Exception ex)
                    {
                        strategyReleaseFailed = true;
                        cleanupFailures.Add(("采集策略释放", ex));
                        _logger.LogWarning(ex, "设备 [{DeviceName}] 采集策略释放失败", device.Name);
                    }
                }

                runtime.ProcessingDrained = processingDrained;
                runtime.SessionReleased = sessionReleased;
                runtime.PhysicalConnectionState = physicalConnectionState;
                runtime.CleanupFailure = cleanupFailures.Count == 0
                    ? null
                    : new AggregateException($"设备 [{device.Name}] 关闭阶段未能全部完成", cleanupFailures.Select(item => item.Error));
                runtime.ResourceReleaseFailed = !sessionReleased || strategyReleaseFailed ||
                                                physicalConnectionState == PhysicalConnectionState.Quarantined;

                state.MarkDisconnected();
                state.SetShutdownResult(
                    collectionStopped: true,
                    processingDrained,
                    sessionReleased,
                    physicalConnectionState,
                    cleanupFailures.Select(item => SanitizeShutdownFailure(item.Stage, item.Error)).ToArray());

                if (runtime.ResourceReleaseFailed)
                    _logger.LogError(runtime.CleanupFailure, "设备 [{DeviceName}] 采集已结束，但会话释放失败；连接状态={PhysicalConnectionState}", device.Name, physicalConnectionState);
                else if (physicalConnectionState == PhysicalConnectionState.SharedInUse)
                    _logger.LogInformation("设备 [{DeviceName}] 的逻辑会话已释放；物理连接仍由其他设备共享", device.Name);
                else
                    _logger.LogInformation("设备 [{DeviceName}] 采集已停止，处理排空={ProcessingDrained}，会话释放={SessionReleased}，物理连接={PhysicalConnectionState}",
                        device.Name, processingDrained, sessionReleased, physicalConnectionState);

                if (!runtime.ResourceReleaseFailed &&
                    _deviceTasks.TryGetValue(device.Id, out var current) && ReferenceEquals(current, runtime))
                    _deviceTasks.TryRemove(device.Id, out _);

                GatewayMetrics.DeviceStopped(protocolMetricTag);
                if (!runtime.ResourceReleaseFailed)
                    cts.Dispose();
            }
        }, CancellationToken.None);

        runtime.Completion = runTask;
    }

    /// <summary>
    /// 停止指定设备的采集任务并释放其通信资源。
    /// </summary>
    public Task StopDeviceAsync(int deviceId, CancellationToken cancellationToken = default, IDisposable? mutationOperation = null) =>
        StopDeviceCoreAsync(deviceId, cancellationToken, preserveSnapshot: false, mutationOperation);

    private async Task StopDeviceCoreAsync(
        int deviceId,
        CancellationToken cancellationToken,
        bool preserveSnapshot,
        IDisposable? mutationOperation = null,
        ShutdownDeadline? shutdownDeadline = null)
    {
        var ownsMutation = mutationOperation is null;
        var mutationLease = mutationOperation ?? await BeginDeviceMutationCoreAsync(deviceId, cancellationToken, allowShutdown: true);
        if (!IsOwnedMutationLease(mutationLease, deviceId))
            throw new InvalidOperationException("设备停止使用了无效或不匹配的配置变更许可。");

        try
        {
        using var lifecycleLock = await _deviceLifecycleLocks.LockAsync(deviceId, cancellationToken);
        Task deviceControlsDrained;
        lock (_shutdownSync)
            deviceControlsDrained = _deviceControlWritesDrained.TryGetValue(deviceId, out var pendingControl)
                ? pendingControl.Task
                : Task.CompletedTask;
        try
        {
            var controlDrainBudget = shutdownDeadline?.Limit(TimeSpan.FromSeconds(10)) ?? TimeSpan.FromSeconds(10);
            await deviceControlsDrained.WaitAsync(controlDrainBudget, cancellationToken);
        }
        catch (TimeoutException exception)
        {
            throw new TimeoutException($"设备 ID={deviceId} 仍有已受理的控制命令，已保留会话并拒绝并发断开。", exception);
        }
        if (preserveSnapshot && _deviceTasks.TryGetValue(deviceId, out var stoppingRuntime))
            stoppingRuntime.PreserveAcceptedSamples = true;
        await StopDeviceRuntimeCoreAsync(deviceId, cancellationToken, shutdownDeadline);

        if (!preserveSnapshot)
        {
            lock (_snapshotStore.SyncRoot)
            {
                ClearDeviceSnapshotData(deviceId);
                _deviceDataPoints.TryRemove(deviceId, out _);
            }
        }

        if (!_runtimeStateStore.GetSnapshot(deviceId).CollectionStopped)
            _runtimeStateStore.MarkStopped(deviceId, "Device stopped");
        _logger.LogInformation("设备 ID [{DeviceId}] 采集任务已停止", deviceId);
        }
        catch
        {
            if (mutationLease is DeviceMutationLease lease)
                lease.Quarantine();
            throw;
        }
        finally
        {
            if (ownsMutation)
                mutationLease.Dispose();
        }
    }

    private async Task StopDeviceRuntimeCoreAsync(
        int deviceId,
        CancellationToken cancellationToken,
        ShutdownDeadline? shutdownDeadline = null)
    {
        if (!_deviceTasks.TryGetValue(deviceId, out var runtime))
            return;

        runtime.RequestStop();
        try
        {
            try
            {
                await runtime.Cancellation.CancelAsync();
            }
            catch (ObjectDisposedException)
            {
                // The runtime may have completed between the lookup and cancellation.
            }

            var stopBudget = shutdownDeadline?.Limit(TimeSpan.FromSeconds(10)) ?? TimeSpan.FromSeconds(10);
            await runtime.Completion.WaitAsync(stopBudget, cancellationToken);
        }
        catch (TimeoutException ex)
        {
            _runtimeStateStore.GetOrAddState(deviceId, $"设备 {deviceId}")
                .SetStatus(DeviceRuntimeStatus.Error, "停止采集超时，旧会话仍未退出");
            throw new TimeoutException($"停止设备 ID={deviceId} 的采集任务超时，已阻止启动冲突会话。", ex);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "设备 ID={DeviceId} 采集任务退出时发生错误", deviceId);
            throw new InvalidOperationException($"设备 ID={deviceId} 的采集任务未能正常排空。", ex);
        }

        if (runtime.ResourceReleaseFailed)
            throw new InvalidOperationException($"设备 ID={deviceId} 的物理通信资源仍未安全释放，运行时已保留以阻止冲突重连。", runtime.CleanupFailure);

        if (_deviceTasks.TryGetValue(deviceId, out var current) && ReferenceEquals(current, runtime))
            _deviceTasks.TryRemove(deviceId, out _);

        if (runtime.ProcessingFailure is not null)
            throw new InvalidOperationException($"设备 ID={deviceId} 的已接受样本存在处理失败。", runtime.ProcessingFailure);
    }

    /// <summary>
    /// 停止所有设备的采集任务并等待后台工作结束。
    /// </summary>
    public async Task StopAllAsync(
        CancellationToken cancellationToken = default,
        bool preserveSnapshotsForShutdown = false,
        ShutdownDeadline? shutdownDeadline = null)
    {
        BeginShutdown();
        using var deadlineCancellation = shutdownDeadline is null
            ? null
            : new CancellationTokenSource(shutdownDeadline.Remaining);
        using var linkedCancellation = deadlineCancellation is null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadlineCancellation.Token);
        var shutdownToken = linkedCancellation.Token;

        var shutdownFailures = new List<Exception>();
        var activeControlDevices = new HashSet<int>();
        Task controlWritesDrained;
        lock (_shutdownSync)
            controlWritesDrained = _controlWritesDrained.Task;

        try
        {
            var controlDrainBudget = shutdownDeadline?.Limit(TimeSpan.FromSeconds(10)) ?? TimeSpan.FromSeconds(10);
            await controlWritesDrained.WaitAsync(controlDrainBudget, shutdownToken);
        }
        catch (Exception exception)
        {
            shutdownFailures.Add(exception);
            lock (_shutdownSync)
                activeControlDevices.UnionWith(_controlWritesByDevice.Keys);
            _logger.LogError(exception, "正在执行的点位控制操作未能在关闭预算内排空；保留相关设备会话，仅清理其他设备。关联设备数={DeviceCount}", activeControlDevices.Count);
        }

        using var stopConcurrency = new SemaphoreSlim(Math.Clamp(_deviceTasks.Count, 1, 8));
        var stopTasks = _deviceTasks.Keys
            .Where(deviceId => !activeControlDevices.Contains(deviceId))
            .Select(async deviceId =>
            {
                var acquired = false;
                try
                {
                    await stopConcurrency.WaitAsync(shutdownToken);
                    acquired = true;
                    await StopDeviceCoreAsync(deviceId, shutdownToken, preserveSnapshotsForShutdown,
                        shutdownDeadline: shutdownDeadline);
                }
                catch (Exception exception)
                {
                    lock (shutdownFailures)
                        shutdownFailures.Add(exception);
                }
                finally
                {
                    if (acquired)
                        stopConcurrency.Release();
                }
            })
            .ToArray();
        try
        {
            await Task.WhenAll(stopTasks);
        }
        catch (Exception exception)
        {
            shutdownFailures.Add(exception);
        }

        if (shutdownFailures.Count > 0)
            throw new AggregateException("设备采集关闭存在未完成阶段。", shutdownFailures);

        _logger.LogInformation("所有采集任务已停止");
    }

    /// <summary>在线程安全边界内拒绝新的采集运行时，并为当前会话固定正常关闭时的队列排空策略。</summary>
    public void BeginShutdown()
    {
        lock (_shutdownSync)
        {
            _isStopping = 1;
            foreach (var runtime in _deviceTasks.Values)
                runtime.PreserveAcceptedSamples = true;
        }
    }

    /// <summary>
    /// 重新加载指定设备配置，并按最新配置恢复采集任务。
    /// </summary>
    public async Task ReloadDeviceAsync(int deviceId, CancellationToken cancellationToken, IDisposable? mutationOperation = null)
    {
        var ownsMutation = mutationOperation is null;
        var mutationLease = mutationOperation ?? await BeginDeviceMutationAsync(deviceId, cancellationToken);
        if (!IsOwnedMutationLease(mutationLease, deviceId))
            throw new InvalidOperationException("设备重载使用了无效或不匹配的配置变更许可。");

        try
        {
        using var scope = _serviceProvider.CreateScope();
        var deviceRepo = scope.ServiceProvider.GetRequiredService<IDeviceRepository>();
        var device = await deviceRepo.GetByIdAsync(deviceId);

        if (device == null || !device.IsEnabled)
        {
            await StopDeviceAsync(deviceId, cancellationToken, mutationLease);
            _runtimeStateStore.MarkStopped(deviceId, "Device is disabled or missing");
            _logger.LogInformation("设备 ID={DeviceId} 未启用或不存在，跳过重新加载", deviceId);
            return;
        }

        await StartDeviceTaskAsync(device, GetDeviceTaskCancellationToken(cancellationToken));
        _logger.LogInformation("设备 ID={DeviceId} 配置已重新加载", deviceId);
        }
        catch
        {
            if (mutationLease is DeviceMutationLease lease)
                lease.Quarantine();
            throw;
        }
        finally
        {
            if (ownsMutation)
                mutationLease.Dispose();
        }
    }

    /// <summary>
    /// 热刷新设备的数据点配置，保持已有的协议连接和采集任务不变。
    /// </summary>
    public async Task RefreshDeviceDataPointsAsync(
        int deviceId,
        CancellationToken cancellationToken = default,
        IDisposable? mutationOperation = null)
    {
        var ownsMutation = mutationOperation is null;
        var mutationLease = mutationOperation ?? await BeginDeviceMutationAsync(deviceId, cancellationToken);
        if (!IsOwnedMutationLease(mutationLease, deviceId))
            throw new InvalidOperationException("点位刷新使用了无效或不匹配的配置变更许可。");

        try
        {
            await RefreshDeviceDataPointsCoreAsync(deviceId, cancellationToken);
        }
        catch
        {
            if (mutationLease is DeviceMutationLease lease)
                lease.Quarantine();
            throw;
        }
        finally
        {
            if (ownsMutation)
                mutationLease.Dispose();
        }
    }

    private async Task RefreshDeviceDataPointsCoreAsync(int deviceId, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _isStopping) != 0)
            throw new InvalidOperationException("网关关闭屏障已建立，不能刷新点位配置。");

        using var refreshLock = await _deviceDataPointRefreshLocks.LockAsync(deviceId, cancellationToken);
        using var scope = _serviceProvider.CreateScope();
        var deviceRepo = scope.ServiceProvider.GetRequiredService<IDeviceRepository>();
        var device = await deviceRepo.GetByIdAsync(deviceId);

        if (device == null)
        {
            lock (_shutdownSync)
            {
                if (_isStopping != 0)
                    throw new InvalidOperationException("网关关闭屏障已建立，不能刷新点位配置。");

                lock (_snapshotStore.SyncRoot)
                {
                    _deviceDataPoints.TryRemove(deviceId, out _);
                    ClearDeviceSnapshotData(deviceId);
                }
            }
            return;
        }

        var enabledPoints = device.DataPoints
            .Where(dp => dp.IsEnabled)
            .ToList();
        lock (_shutdownSync)
        {
            if (_isStopping != 0)
                throw new InvalidOperationException("网关关闭屏障已建立，不能刷新点位配置。");

            lock (_snapshotStore.SyncRoot)
            {
                ReconcileDeviceDataPoints(deviceId, enabledPoints);
                var version = GetDeviceDataPointConfiguration(deviceId).Version + 1;
                _deviceDataPoints[deviceId] = new DeviceDataPointConfiguration(version, enabledPoints.Select(CloneDataPointConfiguration).ToArray());
            }
        }

        if (device.IsEnabled && !IsDeviceCollecting(deviceId))
            await StartDeviceTaskAsync(device, GetDeviceTaskCancellationToken(cancellationToken));

        _logger.LogInformation(
            "设备 ID={DeviceId} 数据点配置已热刷新，启用点位数：{Count}，保持现有连接",
            deviceId,
            enabledPoints.Count);
    }

    /// <summary>
    /// 停止数据聚合任务并结束尚未完成的聚合周期。
    /// </summary>
    public async Task StopAggregatorAsync(bool flushFinalSnapshot = false, CancellationToken cancellationToken = default)
    {
        await _aggregatorStopLock.WaitAsync(cancellationToken);
        try
        {
            var aggregatorCts = Volatile.Read(ref _aggregatorCts);
            var aggregatorTask = Volatile.Read(ref _aggregatorTask);
            if (aggregatorCts != null)
            {
                await aggregatorCts.CancelAsync();
                Exception? aggregatorFailure = null;
                if (aggregatorTask != null)
                {
                    try
                    {
                        await aggregatorTask.WaitAsync(cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        aggregatorFailure = exception;
                    }
                }

                if (aggregatorTask is null || aggregatorTask.IsCompleted)
                {
                    if (ReferenceEquals(Interlocked.CompareExchange(ref _aggregatorCts, null, aggregatorCts), aggregatorCts))
                        aggregatorCts.Dispose();
                    _ = Interlocked.CompareExchange(ref _aggregatorTask, null, aggregatorTask);
                }

                if (aggregatorFailure is not null)
                    throw new InvalidOperationException("数据聚合器未能正常结束。", aggregatorFailure);

                if (aggregatorTask is null || aggregatorTask.IsCompleted)
                    _logger.LogInformation("数据聚合器已停止");
            }

            if (!flushFinalSnapshot)
                return;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            if (!await FlushSnapshotAsync(cts.Token))
                throw new InvalidOperationException("网关关闭时最终快照未被发送通道接受；快照仍保留在运行时内存中。");

            var removed = _snapshotStore.ClearAll();
            _deviceDataPoints.Clear();
            _logger.LogInformation("网关最终快照已完成通道接受，随后清理 {Count} 个缓存点位", removed);
        }
        finally
        {
            _aggregatorStopLock.Release();
        }
    }

    /// <summary>
    /// 按设备标识创建并运行独立采集任务。
    /// </summary>
    public async Task StartDeviceTaskByIdAsync(int deviceId, CancellationToken cancellationToken = default, IDisposable? mutationOperation = null)
    {
        if (Volatile.Read(ref _isStopping) != 0)
            return;

        var ownsMutation = mutationOperation is null;
        var mutationLease = mutationOperation ?? await BeginDeviceMutationAsync(deviceId, cancellationToken);
        if (!IsOwnedMutationLease(mutationLease, deviceId))
            throw new InvalidOperationException("设备启动使用了无效或不匹配的配置变更许可。");

        try
        {
        using var scope = _serviceProvider.CreateScope();
        var deviceRepo = scope.ServiceProvider.GetRequiredService<IDeviceRepository>();
        var device = await deviceRepo.GetByIdAsync(deviceId);

        if (device == null || !device.IsEnabled)
        {
            await StopDeviceAsync(deviceId, cancellationToken, mutationLease);
            _runtimeStateStore.MarkStopped(deviceId, "Device is missing or disabled");
            _logger.LogWarning("设备 ID [{DeviceId}] 不存在或未启用，无法启动采集", deviceId);
            return;
        }

        await StartDeviceTaskAsync(device, cancellationToken);
        }
        catch
        {
            if (mutationLease is DeviceMutationLease lease)
                lease.Quarantine();
            throw;
        }
        finally
        {
            if (ownsMutation)
                mutationLease.Dispose();
        }
    }

    private void ClearDeviceSnapshotData(int deviceId)
    {
        var removedCount = _snapshotStore.ClearDevice(deviceId);
        _logger.LogDebug("设备 ID={DeviceId} 的快照数据已清理，移除 {Count} 个数据点", deviceId, removedCount);
    }

    private void ReconcileDeviceDataPoints(int deviceId, IReadOnlyList<DataPoint> currentPoints)
    {
        if (!_deviceDataPoints.TryGetValue(deviceId, out var previousConfiguration))
            return;

        var currentById = currentPoints.ToDictionary(point => point.Id);
        foreach (var previous in previousConfiguration.Points)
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
        _snapshotStore.RemoveDataPoint(dataPointId);
    }

    private async Task SetDataSnapshotAsync(
        CollectedData collectedData,
        SampleVersion version,
        bool replaceExisting = false,
        DeviceRuntime? runtime = null,
        long? configurationVersion = null,
        CancellationToken cancellationToken = default,
        Action<Exception>? reportProcessingFailure = null)
    {
        if (collectedData.Quality != DataQuality.Good || collectedData.Value == null)
        {
            TryPublishSnapshot(collectedData, runtime, version, DateTime.MinValue);
            return;
        }

        var observedData = CloneCollectedData(collectedData);

        if (!replaceExisting || collectedData.Quality == DataQuality.Good)
        {
            var processingResult = await _processingEngine.ProcessAsync(
                collectedData,
                cancellationToken,
                sideEffect => _snapshotStore.TryApplyForNewerVersion(
                    collectedData.DataPointId,
                    version,
                    () => IsCurrentConfiguration(runtime, configurationVersion, version, collectedData.DeviceId),
                    sideEffect));
            if (processingResult.Disposition == DataProcessingDisposition.Rejected)
            {
                // 拒绝只阻止下发，页面保留质量状态，但不展示未经允许使用的值。
                observedData.Value = null;
                observedData.Quality = processingResult.Quality == DataQuality.Good
                    ? DataQuality.Rejected
                    : processingResult.Quality;
                observedData.ErrorMessage = processingResult.ErrorMessage;
                TryPublishRejectedSnapshot(observedData, runtime, version, configurationVersion);
                _logger.LogDebug("数据点 {Tag} 被规则拒绝：{Error}", collectedData.Tag, processingResult.ErrorMessage);
                return;
            }

            if (processingResult.Disposition == DataProcessingDisposition.Failed)
            {
                var failure = processingResult.Exception ??
                    new InvalidOperationException(processingResult.ErrorMessage ?? "规则处理失败");
                var failureCount = _processingFailureLogCounts.AddOrUpdate(collectedData.DeviceId, 1, static (_, previous) => previous + 1);
                if (failureCount == 1 || failureCount % 100 == 0)
                {
                    _logger.LogError("规则执行失败，设备 ID={DeviceId}，点位={Tag}，连续失败批次={FailureCount}，错误摘要={FailureSummary}",
                        collectedData.DeviceId, collectedData.Tag, failureCount, SanitizeShutdownFailure("规则处理", failure));
                }
                reportProcessingFailure?.Invoke(failure);
                observedData.Value = null;
                observedData.Quality = DataQuality.Bad;
                observedData.ErrorMessage = processingResult.ErrorMessage;
                TryPublishSnapshot(observedData, runtime, version, DateTime.MinValue);
                return;
            }

            if (processingResult.Value != null)
                collectedData.Value = processingResult.Value;

            _processingFailureLogCounts.TryRemove(collectedData.DeviceId, out _);

            collectedData.ErrorMessage = processingResult.ErrorMessage;
            // Do not upgrade a sample whose collection quality was already Bad or Uncertain.
            if (collectedData.Quality == DataQuality.Good)
                collectedData.Quality = processingResult.Quality;
        }

        TryPublishSnapshot(collectedData, runtime, version, UtcNow);
    }

    private bool TryPublishSnapshot(
        CollectedData data,
        DeviceRuntime? runtime,
        SampleVersion version,
        DateTime lastUpdateTime)
    {
        lock (_snapshotStore.SyncRoot)
        {
            if (!IsCurrentConfiguration(runtime, null, version, data.DeviceId))
                return false;

            var accepted = _snapshotStore.TryPublish(CloneCollectedData(data), lastUpdateTime, version);
            if (!accepted)
                GatewayInstrumentation.RecordStaleSnapshotRejected();
            return accepted;
        }
    }

    private bool TryPublishRejectedSnapshot(CollectedData data, DeviceRuntime? runtime, SampleVersion version, long? configurationVersion)
    {
        lock (_snapshotStore.SyncRoot)
        {
            if (!IsCurrentConfiguration(runtime, configurationVersion, version, data.DeviceId))
                return false;

            var accepted = _snapshotStore.TryPublishObserved(
                CloneCollectedData(data),
                data.Value != null ? UtcNow : DateTime.MinValue,
                version);
            if (!accepted)
                GatewayInstrumentation.RecordStaleSnapshotRejected();
            return accepted;
        }
    }

    private bool IsCurrentConfiguration(DeviceRuntime? runtime, long? configurationVersion, SampleVersion version, int deviceId)
    {
        var currentConfigurationVersion = GetDeviceDataPointConfiguration(deviceId).Version;
        if (currentConfigurationVersion != version.ConfigurationVersion ||
            (configurationVersion.HasValue && currentConfigurationVersion != configurationVersion.Value))
            return false;

        if (runtime == null)
            return version.SessionVersion == 0 && !_deviceTasks.ContainsKey(deviceId);

        if ((runtime.IsStopping && !runtime.PreserveAcceptedSamples) ||
            !_deviceTasks.TryGetValue(runtime.DeviceId, out var currentRuntime) ||
            !ReferenceEquals(currentRuntime, runtime) ||
            runtime.SessionVersion != version.SessionVersion)
        {
            return false;
        }

        return true;
    }

    private long NextSampleSequence() => Interlocked.Increment(ref _nextSampleSequence);

    private static TaskCompletionSource CompletedControlWrites()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        completion.SetResult();
        return completion;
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

    private static DataPoint CloneDataPointConfiguration(DataPoint point) => new()
    {
        Id = point.Id,
        DeviceId = point.DeviceId,
        Name = point.Name,
        Tag = point.Tag,
        Description = point.Description,
        Address = point.Address,
        DataType = point.DataType,
        Scale = point.Scale,
        Offset = point.Offset,
        Unit = point.Unit,
        ModbusSlaveId = point.ModbusSlaveId,
        ModbusByteOrder = point.ModbusByteOrder,
        RegisterLength = point.RegisterLength,
        IsEnabled = point.IsEnabled,
        IsControllable = point.IsControllable,
        CreatedAt = point.CreatedAt,
        Device = point.Device == null ? null : new Device
        {
            Id = point.Device.Id,
            Code = point.Device.Code,
            Name = point.Device.Name
        }
    };
/// <summary>
/// 声明设备采集、数据处理与实时快照运行所需的配置项，并集中表达默认值及其业务用途。
/// </summary>

    private sealed record DeviceDataPointConfiguration(long Version, IReadOnlyList<DataPoint> Points);
/// <summary>
/// 承载单台设备的运行周期，协调采集启动、停止与运行状态更新。
/// </summary>

    private sealed class DeviceRuntime(int deviceId, long sessionVersion, CancellationTokenSource cancellation)
    {
        private int _isStopping;

        public int DeviceId { get; } = deviceId;
        public long SessionVersion { get; } = sessionVersion;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public Task Completion { get; set; } = Task.CompletedTask;
        public RawDataChannel RawDataChannel { get; set; } = null!;
        public bool PreserveAcceptedSamples { get; set; }
        public Exception? ProcessingFailure { get; set; }
        public Exception? CleanupFailure { get; set; }
        public bool ProcessingDrained { get; set; }
        public bool SessionReleased { get; set; }
        public PhysicalConnectionState PhysicalConnectionState { get; set; } = PhysicalConnectionState.Unknown;
        public bool ResourceReleaseFailed { get; set; }
        public bool IsStopping => Volatile.Read(ref _isStopping) != 0;
        /// <summary>
        /// 通知设备采集任务退出当前循环并进入释放流程。
        /// </summary>
        public void RequestStop() => Interlocked.Exchange(ref _isStopping, 1);
    }
}
