using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Abstractions.Sending;
using EdgeGateway.Application.Common.Concurrency;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Configuration;
using EdgeGateway.Application.Sending.Models;
using EdgeGateway.Domain.Channels;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Text.Json;

namespace EdgeGateway.Application.Sending;

/// <summary>
/// Routes the latest collected snapshot to independent per-channel workers.
/// A slow destination can fill only its own one-item queue; newer snapshots replace older queued snapshots.
/// </summary>
public sealed class DataSendService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ISendStrategyRegistry _strategyRegistry;
    private readonly ILogger<DataSendService> _logger;
    private readonly AsyncKeyedLock<int> _channelLocks = new();
    private readonly ConcurrentDictionary<int, ChannelSendRuntime> _runtimes = new();
    private readonly ConcurrentDictionary<int, DateTimeOffset> _channelInitializationRetryAfter = new();
    private readonly ConcurrentDictionary<int, byte> _scheduledChannelInitializations = new();
    private readonly SemaphoreSlim _cacheRefreshLock = new(1, 1);
    private readonly SemaphoreSlim _sendConcurrencyLimiter;
    private readonly object _cacheSync = new();
    private readonly object _disposeSync = new();
    private readonly TaskCompletionSource _disposeCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _queueMaintenanceTask;
    private readonly HashSet<int> _initializingChannelIds = [];
    private readonly TimeSpan _cacheExpiration;
    private readonly TimeProvider _timeProvider;
    private readonly IReliableMessageStore _reliableMessageStore;
    private readonly ReliableQueueOptions _reliableQueueOptions;
    private readonly CancellationTokenSource _serviceLifetimeCancellation = new();
    private readonly ProcessedDataBus _processedDataBus;
    private readonly DataRouter _dataRouter;
    private ChannelCacheSnapshot _channelCache = new([], DateTime.MinValue, 0);
    private int _disposed;

    public DataSendService(
        IServiceProvider serviceProvider,
        ISendStrategyRegistry strategyRegistry,
        ILogger<DataSendService> logger,
        IOptions<GatewayOptions> options,
        IReliableMessageStore reliableMessageStore,
        TimeProvider? timeProvider = null)
    {
        _serviceProvider = serviceProvider;
        _strategyRegistry = strategyRegistry;
        _logger = logger;
        _cacheExpiration = TimeSpan.FromSeconds(options.Value.Send.ChannelCacheExpirationSeconds);
        _sendConcurrencyLimiter = new SemaphoreSlim(Math.Max(1, options.Value.Send.MaxConcurrentChannels));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _reliableMessageStore = reliableMessageStore;
        _reliableQueueOptions = options.Value.ReliableQueue;
        _processedDataBus = new ProcessedDataBus();
        _dataRouter = new DataRouter(_processedDataBus, RouteSnapshotAsync, logger);
        _queueMaintenanceTask = Task.Run(MaintainReliableQueueAsync);
    }

    public long DroppedProcessedSnapshotCount => _processedDataBus.DroppedSnapshotCount;

    /// <summary>Loads and starts each enabled channel independently.</summary>
    public async Task InitializeChannelsAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        using var scope = _serviceProvider.CreateScope();
        var channelRepository = scope.ServiceProvider.GetRequiredService<IChannelRepository>();
        var enabledChannels = (await channelRepository.GetEnabledAsync()).ToList();
        _logger.LogInformation("正在初始化 {Count} 个发送通道", enabledChannels.Count);

        try
        {
            var retention = TimeSpan.FromDays(Math.Clamp(_reliableQueueOptions.TerminalRetentionDays, 1, 365));
            await _reliableMessageStore.CleanupAsync(_timeProvider.GetUtcNow(), retention, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "清理历史可靠队列消息失败；队列 Worker 会稍后重试");
        }

        var initializationTasks = enabledChannels.Select(async channel =>
        {
            try
            {
                await InitializeChannelRuntimeAsync(channel.Id, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug("发送通道 [{ChannelName}] 初始化已取消", channel.Name);
            }
            catch (Exception ex)
            {
                _channelInitializationRetryAfter[channel.Id] = _timeProvider.GetUtcNow().AddSeconds(5);
                _logger.LogError(ex, "初始化通道 [{ChannelName}] 失败", channel.Name);
            }
        }).ToArray();
        var allInitializations = Task.WhenAll(initializationTasks);
        try
        {
            // Do not hold device collection startup behind one slow or unavailable destination.
            await allInitializations.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        }
        catch (TimeoutException)
        {
            var pendingCount = enabledChannels.Count(channel => !_runtimes.ContainsKey(channel.Id));
            _logger.LogWarning("仍有 {PendingCount} 个发送通道正在后台初始化；设备采集将继续启动", pendingCount);
        }

        await RefreshChannelsCacheAsync(force: true, cancellationToken);
        _logger.LogInformation("发送通道初始化完成，成功：{Count}/{Total}", _runtimes.Count, enabledChannels.Count);
    }

    /// <summary>Recreates one channel runtime using its current persisted configuration.</summary>
    public async Task EnableChannelAsync(int channelId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        await InitializeChannelRuntimeAsync(channelId, cancellationToken);
        await RefreshChannelsCacheAsync(force: true, cancellationToken);
    }

    /// <summary>Stops a channel worker and waits for its in-flight and queued latest snapshot to finish.</summary>
    public async Task DisableChannelAsync(int channelId)
    {
        using var channelLock = await _channelLocks.LockAsync(channelId);
        RemoveChannelFromCache(channelId);
        await StopChannelRuntimeLockedAsync(channelId);
    }

    /// <summary>Refreshes channel configuration and mappings without blocking sends on other channels.</summary>
    public Task RefreshChannelsCacheForceAsync() => RefreshChannelsCacheAsync(force: true);

    /// <summary>
    /// Publishes a bounded processed snapshot and returns without waiting for routing or network delivery.
    /// The router fans it out to independent bounded per-channel queues.
    /// </summary>
    public Task DispatchAsync(IEnumerable<CollectedData> collectedData, CancellationToken cancellationToken = default)
    {
        if (IsDisposed)
            return Task.CompletedTask;

        cancellationToken.ThrowIfCancellationRequested();
        if (!_processedDataBus.TryPublish(collectedData.ToArray(), cancellationToken, out var droppedCount))
            return Task.CompletedTask;
        if (droppedCount > 0 && (droppedCount == 1 || droppedCount % 1000 == 0))
            _logger.LogWarning("Processed data queue is full; replaced {DroppedCount} older snapshots", droppedCount);

        return Task.CompletedTask;
    }

    private async Task RouteSnapshotAsync(
        IReadOnlyList<CollectedData> collectedData,
        CancellationToken cancellationToken)
    {
        if (IsDisposed)
            return;

        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = await GetCachedChannelsAsync(cancellationToken);
        var dataIndex = collectedData.ToDictionary(data => data.DataPointId);
        await Task.WhenAll(snapshot.Channels.Select(channel =>
        {
            return QueueChannelSnapshotAsync(snapshot, channel, dataIndex, cancellationToken);
        }));
    }

    private async Task QueueChannelSnapshotAsync(
        ChannelCacheSnapshot snapshot,
        Channel channel,
        IReadOnlyDictionary<int, CollectedData> dataIndex,
        CancellationToken cancellationToken)
    {
        var enabledMappings = channel.DataPointMappings
            .Where(mapping => mapping.IsEnabled && mapping.DataPointId.HasValue)
            .ToList();
        if (enabledMappings.Count == 0)
            return;

        var channelData = enabledMappings
            .Select(mapping => dataIndex.TryGetValue(mapping.DataPointId!.Value, out var data)
                ? CloneCollectedData(data)
                : CreatePlaceholderData(mapping))
            .ToList();

        var package = new SendPackage
        {
            Channel = channel,
            DataList = channelData,
            Mappings = enabledMappings
        };

        using var channelLock = await _channelLocks.LockAsync(channel.Id, cancellationToken);
        if (IsDisposed || cancellationToken.IsCancellationRequested)
            return;

        // A refresh or channel change may have replaced this cached configuration while this dispatch waited.
        var currentSnapshot = Volatile.Read(ref _channelCache);
        if (!ReferenceEquals(currentSnapshot.Find(channel.Id), channel))
            return;

        if (channel.EnableOfflineStorage)
        {
            var createdAt = _timeProvider.GetUtcNow();
            var ttlHours = Math.Clamp(_reliableQueueOptions.MessageTtlHours, 1, 8760);
            var queuedMessage = new ReliableQueueMessage
            {
                MessageId = package.MessageId,
                ChannelId = channel.Id,
                ChannelVersion = ChannelConfigurationVersion.Compute(channel),
                Payload = JsonSerializer.Serialize(channelData.Select(ReliableTelemetrySample.From)),
                CreatedAt = createdAt,
                ExpiresAt = createdAt.AddHours(ttlHours)
            };

            try
            {
                var maxBytes = Math.Max(1, _reliableQueueOptions.MaxPayloadBytes);
                var retention = TimeSpan.FromDays(Math.Clamp(_reliableQueueOptions.TerminalRetentionDays, 1, 365));
                var queued = await _reliableMessageStore.EnqueueAsync(queuedMessage, maxBytes, retention, cancellationToken);
                if (!queued)
                {
                    _logger.LogError("通道 [{ChannelName}] 可靠队列已达到磁盘配额，消息 {MessageId} 未发送", channel.Name, package.MessageId);
                    return;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "通道 [{ChannelName}] 持久化可靠消息失败；为避免未持久化发送，本条数据不会下发", channel.Name);
                return;
            }
        }

        if (!_runtimes.TryGetValue(channel.Id, out var runtime))
        {
            ScheduleChannelInitialization(channel.Id);
            return;
        }

        if (channel.EnableOfflineStorage)
            return;

        if (!runtime.TryEnqueue(package, out var droppedCount))
        {
            _logger.LogDebug("通道 [{ChannelName}] 已停止，跳过本次数据快照", channel.Name);
            return;
        }

        if (droppedCount > 0 && (droppedCount == 1 || droppedCount % 1000 == 0))
            _logger.LogWarning("通道 [{ChannelName}] 最新值队列已满，累计替换 {DroppedCount} 个待发送快照", channel.Name, droppedCount);
    }

    private async Task InitializeChannelRuntimeAsync(
        int channelId,
        CancellationToken cancellationToken,
        bool onlyIfMissing = false)
    {
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _serviceLifetimeCancellation.Token);
        cancellationToken = linkedCancellation.Token;
        using var channelLock = await _channelLocks.LockAsync(channelId, cancellationToken);
        lock (_disposeSync)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            _initializingChannelIds.Add(channelId);
        }

        try
        {
            if (onlyIfMissing && _runtimes.ContainsKey(channelId))
                return;

            if (onlyIfMissing &&
                _channelInitializationRetryAfter.TryGetValue(channelId, out var retryAfter) &&
                retryAfter > _timeProvider.GetUtcNow())
                return;

            using var scope = _serviceProvider.CreateScope();
            var channelRepository = scope.ServiceProvider.GetRequiredService<IChannelRepository>();
            var channel = await channelRepository.GetByIdAsync(channelId);
            if (channel is null || !channel.IsEnabled)
            {
                await StopChannelRuntimeLockedAsync(channelId);
                RemoveChannelFromCache(channelId);
                _logger.LogWarning("启用通道失败：通道 ID={ChannelId} 不存在或未启用", channelId);
                return;
            }

            await StopChannelRuntimeLockedAsync(channelId);
            ISendStrategy strategy;
            try
            {
                strategy = await CreateStrategyAsync(channel, cancellationToken);
            }
            catch
            {
                _channelInitializationRetryAfter[channelId] = _timeProvider.GetUtcNow().AddSeconds(5);
                throw;
            }

            _channelInitializationRetryAfter.TryRemove(channelId, out _);
            var runtime = CreateChannelSendRuntime(channel, strategy);
            if (!TryRegisterRuntime(channel.Id, runtime))
            {
                await runtime.StopAsync();
                ObjectDisposedException.ThrowIf(IsDisposed, this);
            }

            _logger.LogInformation("发送通道已启用：{ChannelName} (ID={Id})", channel.Name, channelId);
        }
        finally
        {
            lock (_disposeSync)
                _initializingChannelIds.Remove(channelId);
        }
    }

    private void ScheduleChannelInitialization(int channelId)
    {
        if (IsDisposed ||
            (_channelInitializationRetryAfter.TryGetValue(channelId, out var retryAfter) &&
             retryAfter > _timeProvider.GetUtcNow()) ||
            !_scheduledChannelInitializations.TryAdd(channelId, 0))
            return;

        var lifetimeToken = _serviceLifetimeCancellation.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await InitializeChannelRuntimeAsync(channelId, lifetimeToken, onlyIfMissing: true);
            }
            catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
            {
                // Service shutdown cancels any deferred connection attempts.
            }
            catch (Exception ex)
            {
                _channelInitializationRetryAfter[channelId] = _timeProvider.GetUtcNow().AddSeconds(5);
                _logger.LogError(ex, "后台初始化发送通道 ID={ChannelId} 失败；5 秒后可重试", channelId);
            }
            finally
            {
                _scheduledChannelInitializations.TryRemove(channelId, out _);
            }
        });
    }

    private bool TryRegisterRuntime(int channelId, ChannelSendRuntime runtime)
    {
        lock (_disposeSync)
        {
            if (_disposed != 0)
                return false;

            _runtimes[channelId] = runtime;
            return true;
        }
    }

    private ChannelSendRuntime CreateChannelSendRuntime(Channel channel, ISendStrategy strategy) =>
        new(channel.Id, channel.Name, strategy, _logger, channel.SendIntervalMs, channel.SendTimeoutMs,
            _sendConcurrencyLimiter, _timeProvider, channel, channel.EnableOfflineStorage,
            ChannelConfigurationVersion.Compute(channel), _reliableMessageStore, _reliableQueueOptions);

    public Task ExpireReliableQueueForChannelAsync(int channelId, CancellationToken cancellationToken = default) =>
        _reliableMessageStore.ExpireChannelAsync(channelId, "Channel was deleted", cancellationToken);

    public Task<ReliableQueueStatistics> GetReliableQueueStatisticsAsync(CancellationToken cancellationToken = default) =>
        _reliableMessageStore.GetStatisticsAsync(cancellationToken);

    private async Task MaintainReliableQueueAsync()
    {
        var intervalMinutes = Math.Clamp(_reliableQueueOptions.MaintenanceIntervalMinutes, 1, 1440);
        var checkpointMinutes = Math.Clamp(_reliableQueueOptions.CheckpointIntervalMinutes, intervalMinutes, 10080);
        var nextCheckpointAt = _timeProvider.GetUtcNow().AddMinutes(checkpointMinutes);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(intervalMinutes), _timeProvider);

        try
        {
            while (await timer.WaitForNextTickAsync(_serviceLifetimeCancellation.Token))
            {
                try
                {
                    var now = _timeProvider.GetUtcNow();
                    var retention = TimeSpan.FromDays(Math.Clamp(_reliableQueueOptions.TerminalRetentionDays, 1, 365));
                    await _reliableMessageStore.CleanupAsync(now, retention, _serviceLifetimeCancellation.Token);
                    if (now >= nextCheckpointAt)
                    {
                        await _reliableMessageStore.CheckpointAsync(_serviceLifetimeCancellation.Token);
                        nextCheckpointAt = now.AddMinutes(checkpointMinutes);
                    }
                }
                catch (OperationCanceledException) when (_serviceLifetimeCancellation.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception, "可靠队列清理或 WAL checkpoint 失败");
                }
            }
        }
        catch (OperationCanceledException) when (_serviceLifetimeCancellation.IsCancellationRequested)
        {
            // The service owns the queue maintenance lifetime.
        }
    }

    private async Task<ChannelCacheSnapshot> GetCachedChannelsAsync(CancellationToken cancellationToken)
    {
        var snapshot = Volatile.Read(ref _channelCache);
        if (DateTime.UtcNow - snapshot.UpdatedAtUtc < _cacheExpiration)
            return snapshot;

        await RefreshChannelsCacheAsync(cancellationToken: cancellationToken);
        return Volatile.Read(ref _channelCache);
    }

    private async Task RefreshChannelsCacheAsync(bool force = false, CancellationToken cancellationToken = default)
    {
        await _cacheRefreshLock.WaitAsync(cancellationToken);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var observedSnapshot = Volatile.Read(ref _channelCache);
                if (!force && DateTime.UtcNow - observedSnapshot.UpdatedAtUtc < _cacheExpiration)
                    return;

                Channel[] channels;
                using (var scope = _serviceProvider.CreateScope())
                {
                    var channelRepository = scope.ServiceProvider.GetRequiredService<IChannelRepository>();
                    channels = (await channelRepository.GetEnabledWithMappingsAsync()).ToArray();
                }

                lock (_cacheSync)
                {
                    var currentSnapshot = Volatile.Read(ref _channelCache);
                    if (currentSnapshot.Version != observedSnapshot.Version)
                        continue;

                    Volatile.Write(ref _channelCache,
                        new ChannelCacheSnapshot(channels, DateTime.UtcNow, currentSnapshot.Version + 1));
                    return;
                }
            }
        }
        finally
        {
            _cacheRefreshLock.Release();
        }
    }

    private void RemoveChannelFromCache(int channelId)
    {
        lock (_cacheSync)
        {
            var currentSnapshot = Volatile.Read(ref _channelCache);
            var channels = currentSnapshot.Channels.Where(channel => channel.Id != channelId).ToArray();
            if (channels.Length == currentSnapshot.Channels.Length)
                return;

            Volatile.Write(ref _channelCache,
                new ChannelCacheSnapshot(channels, currentSnapshot.UpdatedAtUtc, currentSnapshot.Version + 1));
        }
    }

    private async Task StopChannelRuntimeLockedAsync(int channelId)
    {
        if (!_runtimes.TryGetValue(channelId, out var runtime))
            return;

        try
        {
            // Keep the runtime registered until its queue is drained and its strategy is disposed.
            await runtime.StopAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "停止通道 [{ChannelId}] 发送 Worker 时发生错误", channelId);
        }
        finally
        {
            _runtimes.TryRemove(channelId, out _);
        }
    }

    private async Task<ISendStrategy> CreateStrategyAsync(Channel channel, CancellationToken cancellationToken)
    {
        if (channel.EnableOfflineStorage && channel.Protocol == SendProtocol.Mqtt && channel.MqttQos.GetValueOrDefault() == 0)
            throw new InvalidOperationException("启用可靠队列时 MQTT QoS 必须为 1 或 2，以使用 Broker 发布确认。");
        if (channel.EnableOfflineStorage && channel.Protocol == SendProtocol.Http && string.Equals(channel.HttpMode, "server", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("HTTP 服务端模式不提供发送确认，不能启用离线可靠队列。");

        var strategy = _strategyRegistry.Resolve(channel.Protocol);
        try
        {
            var timeoutMs = Math.Clamp(channel.SendTimeoutMs, 100, 120000);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMs), _timeProvider);
            using var initialization = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            try
            {
                await strategy.InitializeAsync(channel, initialization.Token);
            }
            catch (OperationCanceledException exception) when
                (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"发送通道初始化超时（{timeoutMs}ms）", exception);
            }

            return strategy;
        }
        catch
        {
            try { await strategy.DisposeAsync(); }
            catch (Exception ex) { _logger.LogWarning(ex, "释放初始化失败的通道策略：{ChannelId}", channel.Id); }
            throw;
        }
    }

    private static CollectedData CloneCollectedData(CollectedData data) => new()
    {
        Tag = data.Tag,
        DataPointName = data.DataPointName,
        DataPointId = data.DataPointId,
        DeviceId = data.DeviceId,
        DeviceName = data.DeviceName,
        Value = CloneValue(data.Value),
        RawValue = CloneValue(data.RawValue),
        RawRegisters = data.RawRegisters is null ? null : [.. data.RawRegisters],
        ErrorMessage = data.ErrorMessage,
        Unit = data.Unit,
        Quality = data.Quality,
        Timestamp = data.Timestamp,
        ReadBatchSize = data.ReadBatchSize
    };

    private static object? CloneValue(object? value) => value switch
    {
        byte[] bytes => bytes.ToArray(),
        ushort[] words => words.ToArray(),
        Array array => array.Clone(),
        _ => value
    };

    private static CollectedData CreatePlaceholderData(ChannelDataPointMapping mapping) => new()
    {
        DataPointId = mapping.DataPointId ?? 0,
        Tag = mapping.DataPoint?.Tag ?? mapping.DataPointTag ?? string.Empty,
        DataPointName = mapping.DataPoint?.Name ?? mapping.DataPointName ?? string.Empty,
        DeviceId = mapping.DataPoint?.DeviceId ?? 0,
        DeviceName = mapping.DataPoint?.Device?.Name ?? "Unknown",
        Value = null,
        Quality = DataQuality.Uncertain,
        Timestamp = DateTime.UtcNow
    };

    public async Task DisposeAllAsync()
    {
        var ownsDisposal = false;
        int[] channelIds;
        lock (_disposeSync)
        {
            if (_disposed == 0)
            {
                _disposed = 1;
                ownsDisposal = true;
                channelIds = _runtimes.Keys
                    .Concat(Volatile.Read(ref _channelCache).Channels.Select(channel => channel.Id))
                    .Concat(_initializingChannelIds)
                    .Concat(_scheduledChannelInitializations.Keys)
                    .Distinct()
                    .ToArray();
            }
            else
                channelIds = [];
        }

        if (!ownsDisposal)
        {
            await _disposeCompletion.Task;
            return;
        }

        try
        {
            _serviceLifetimeCancellation.Cancel();
            await _dataRouter.StopAsync();
            await Task.WhenAll(channelIds.Select(StopChannelRuntimeAsync));
            await _queueMaintenanceTask;
            var retention = TimeSpan.FromDays(Math.Clamp(_reliableQueueOptions.TerminalRetentionDays, 1, 365));
            await _reliableMessageStore.CleanupAsync(_timeProvider.GetUtcNow(), retention);
            await _reliableMessageStore.CheckpointAsync();
            _sendConcurrencyLimiter.Dispose();
        }
        finally
        {
            _disposeCompletion.TrySetResult();
        }
    }

    private async Task StopChannelRuntimeAsync(int channelId)
    {
        using var channelLock = await _channelLocks.LockAsync(channelId);
        await StopChannelRuntimeLockedAsync(channelId);
    }

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    private sealed record ChannelCacheSnapshot(Channel[] Channels, DateTime UpdatedAtUtc, long Version)
    {
        public Channel? Find(int channelId) => Channels.FirstOrDefault(channel => channel.Id == channelId);
    }
}
