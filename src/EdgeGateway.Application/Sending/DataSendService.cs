// 业务说明：本应用模块编排发送通道的数据路由、排队与协议投递的业务流程，集中执行规则校验并通过抽象接口调用运行能力。
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Abstractions.Sending;
using EdgeGateway.Application.Common.Concurrency;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Configuration;
using EdgeGateway.Application.Sending.Models;
using EdgeGateway.Application.Diagnostics;
using EdgeGateway.Domain.Channels;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Text.Json;

namespace EdgeGateway.Application.Sending;

/// <summary>
/// 编排发送通道路由、排队和协议投递业务流程，保证状态校验、数据变更和外部调用按规则执行。
/// Routes the latest collected snapshot to independent per-channel workers.
/// A slow destination can fill only its own one-item queue; newer snapshots replace older queued snapshots.
/// </summary>
public sealed class DataSendService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ISendStrategyRegistry _strategyRegistry;
    private readonly ILogger<DataSendService> _logger;
    private readonly AsyncKeyedLock<int> _channelLocks = new();
    private readonly AsyncKeyedLock<int> _channelIngressLocks = new();
    private readonly ConcurrentDictionary<int, ChannelSendRuntime> _runtimes = new();
    private readonly ConcurrentDictionary<int, DateTimeOffset> _channelInitializationRetryAfter = new();
    private readonly ConcurrentDictionary<int, string> _channelInitializationLastError = new();
    private readonly ConcurrentDictionary<int, ChannelCapabilityValidationResult> _channelCapabilityErrors = new();
    private readonly ConcurrentDictionary<int, ActiveChannelGeneration> _activeChannelGenerations = new();
    private readonly ConcurrentDictionary<int, Task> _scheduledChannelInitializations = new();
    private readonly ConcurrentDictionary<long, Task> _deferredCleanupTasks = new();
    private readonly SemaphoreSlim _cacheRefreshLock = new(1, 1);
    private readonly SemaphoreSlim _channelSupervisorConcurrency;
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
    private readonly SendOptions _sendOptions;
    private readonly CancellationTokenSource _serviceLifetimeCancellation = new();
    private ChannelCacheSnapshot _channelCache = new([], new Dictionary<int, ChannelRouteGeneration>(), DateTime.MinValue, 0);
    private Task? _cacheRefreshTask;
    private Task? _deferredShutdownFinalization;
    private ShutdownDeadline? _disposeDeadline;
    private int _disposed;
    private int _shutdownPrimitivesDisposed;
    private int _activeIngress;
    private long _nextDeferredCleanupId;
    private TaskCompletionSource _ingressDrained = CompletedSignal();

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
        var sendPermitCapacity = Math.Max(1, options.Value.Send.MaxConcurrentChannels);
        _sendConcurrencyLimiter = new SemaphoreSlim(sendPermitCapacity);
        GatewayInstrumentation.RecordSendPermitCapacity(sendPermitCapacity);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _reliableMessageStore = reliableMessageStore;
        _reliableQueueOptions = options.Value.ReliableQueue;
        _sendOptions = options.Value.Send;
        _channelSupervisorConcurrency = new SemaphoreSlim(Math.Clamp(_sendOptions.MaxConcurrentChannels, 1, 8));
        _queueMaintenanceTask = Task.Run(MaintainReliableQueueAsync);
    }

    /// <summary>先发布可靠队列入口，再在后台独立启动各通道网络连接。</summary>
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

        // 路由刷新只读取配置、验证能力并激活本地队列代际；它会登记网络初始化任务，但不等待连接。
        await RefreshChannelsCacheAsync(force: true, cancellationToken);

        var initializationTasks = _scheduledChannelInitializations.Values.ToArray();
        if (initializationTasks.Length == 0)
        {
            _logger.LogInformation("发送通道本地路由已就绪，成功启动：{Count}/{Total}", _runtimes.Count, enabledChannels.Count);
            return;
        }

        var allInitializations = Task.WhenAll(initializationTasks);
        var startupBudget = TimeSpan.FromMilliseconds(Math.Clamp(_sendOptions.StartupChannelInitializationBudgetMs, 0, 120000));
        if (startupBudget > TimeSpan.Zero)
        {
            try
            {
                await allInitializations.WaitAsync(startupBudget, cancellationToken);
            }
            catch (TimeoutException)
            {
                var pendingCount = enabledChannels.Count(channel => !_runtimes.ContainsKey(channel.Id));
                _logger.LogWarning("仍有 {PendingCount} 个发送通道正在后台连接；本地可靠入口已就绪，采集继续启动", pendingCount);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
        }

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
        using (await _channelIngressLocks.LockAsync(channelId))
            RemoveChannelFromCache(channelId);
        await StopChannelRuntimeLockedAsync(channelId);
    }

    /// <summary>Refreshes channel configuration and mappings without blocking sends on other channels.</summary>
    public Task RefreshChannelsCacheForceAsync() => RefreshChannelsCacheAsync(force: true);

    /// <summary>查询指定启用发送通道是否已建立独立运行时，供服务就绪检查识别通道降级。</summary>
    public bool IsChannelRuntimeRunning(int channelId) =>
        _runtimes.TryGetValue(channelId, out var runtime) && runtime.IsWorkerHealthy;

    /// <summary>判断目标配置代际是否已由健康 Worker 接管，避免状态落库失败后重复重启并推进队列代际。</summary>
    public bool IsChannelRuntimeApplied(int channelId, string configurationVersion)
    {
        if (!_runtimes.TryGetValue(channelId, out var runtime) || !runtime.IsWorkerHealthy ||
            !_activeChannelGenerations.TryGetValue(channelId, out var activeGeneration) ||
            !string.Equals(activeGeneration.Version, configurationVersion, StringComparison.Ordinal) ||
            runtime.Generation != activeGeneration.Generation)
            return false;

        var route = Volatile.Read(ref _channelCache).FindRoute(channelId);
        return route is not null && route.Generation == activeGeneration.Generation &&
               string.Equals(route.Version, configurationVersion, StringComparison.Ordinal);
    }

    /// <summary>判断通道运行时是否已释放，删除恢复仅在满足该条件后清理队列。</summary>
    public bool IsChannelRuntimeReleased(int channelId) => !_runtimes.ContainsKey(channelId);

    /// <summary>读取通道缓存入口、实际发送循环和传输连接状态，供管理端区分可入队与已连接。</summary>
    public ChannelRuntimeStatus GetChannelRuntimeStatus(int channelId)
    {
        var snapshot = Volatile.Read(ref _channelCache);
        var channel = snapshot.Find(channelId);
        var route = snapshot.FindRoute(channelId);
        var ingressReady = channel?.IsEnabled == true && route is { Generation: > 0 };
        DateTimeOffset? nextRetryAt = _channelInitializationRetryAfter.TryGetValue(channelId, out var retryAt)
            ? retryAt
            : null;
        if (_runtimes.TryGetValue(channelId, out var runtime))
            return new ChannelRuntimeStatus(
                ingressReady,
                runtime.WorkerState,
                runtime.TransportState,
                runtime.WorkerRestartCount,
                runtime.Generation,
                runtime.ResourcesReleased,
                runtime.LastError ?? _channelInitializationLastError.GetValueOrDefault(channelId),
                runtime.LastSuccessAt,
                nextRetryAt,
                _channelCapabilityErrors.GetValueOrDefault(channelId)?.ErrorCode,
                _channelCapabilityErrors.GetValueOrDefault(channelId)?.ErrorMessage);

        return new ChannelRuntimeStatus(
            ingressReady,
            _channelCapabilityErrors.ContainsKey(channelId)
                ? "ConfigurationError"
                : channel?.IsEnabled == true
                    ? _channelInitializationRetryAfter.ContainsKey(channelId) ? "WaitingToRetry" : "Starting"
                    : "Stopped",
            "Unknown",
            0,
            route?.Generation ?? 0,
            true,
            _channelInitializationLastError.GetValueOrDefault(channelId),
            null,
            nextRetryAt,
            _channelCapabilityErrors.GetValueOrDefault(channelId)?.ErrorCode,
            _channelCapabilityErrors.GetValueOrDefault(channelId)?.ErrorMessage);
    }

    /// <summary>返回仍由发送服务持有的通道 Runtime 数量，供关停报告标明未完成资源。</summary>
    public int ActiveChannelRuntimeCount => _runtimes.Count;

    /// <summary>
    /// Publishes a bounded processed snapshot and returns without waiting for routing or network delivery.
    /// The router fans it out to independent bounded per-channel queues.
    /// </summary>
    public async Task DispatchAsync(IEnumerable<CollectedData> collectedData, CancellationToken cancellationToken = default)
    {
        var results = await DispatchWithResultAsync(collectedData, cancellationToken).ConfigureAwait(false);
        var rejected = results.FirstOrDefault(result => result.Status is IngressStatus.Rejected or IngressStatus.NotRunning);
        if (rejected is not null)
            throw new InvalidOperationException(rejected.Reason ?? $"通道 {rejected.ChannelId} 未接受本次遥测快照");
    }

    /// <summary>把周期快照直接交给各通道入口；可靠通道仅在 SQLite 提交后返回已接受。</summary>
    public async Task<IReadOnlyList<IngressResult>> DispatchWithResultAsync(
        IEnumerable<CollectedData> collectedData,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryEnterIngress())
            return [new IngressResult(0, IngressStatus.NotRunning, string.Empty, "发送服务正在排空或已停止")];

        try
        {
            var snapshot = await GetCachedChannelsAsync(cancellationToken).ConfigureAwait(false);
            var dataIndex = collectedData.ToDictionary(data => data.DataPointId);
            var routes = await Task.WhenAll(snapshot.Channels.Select(channel =>
                QueueChannelSnapshotAsync(snapshot, channel, dataIndex, cancellationToken))).ConfigureAwait(false);
            foreach (var route in routes)
                GatewayInstrumentation.RecordIngress(route.Status);
            return routes;
        }
        finally
        {
            ExitIngress();
        }
    }

    private async Task<IngressResult> QueueChannelSnapshotAsync(
        ChannelCacheSnapshot snapshot,
        Channel channel,
        IReadOnlyDictionary<int, CollectedData> dataIndex,
        CancellationToken cancellationToken)
    {
        var channelCopy = ChannelSnapshot.Copy(channel);
        var enabledMappings = channelCopy.DataPointMappings
            .Where(mapping => mapping.IsEnabled && mapping.DataPointId.HasValue)
            .ToList();
        if (enabledMappings.Count == 0)
            return new IngressResult(channel.Id, IngressStatus.Skipped, string.Empty, "通道没有启用的数据点映射");

        var channelData = enabledMappings
            .Select(mapping => dataIndex.TryGetValue(mapping.DataPointId!.Value, out var data)
                ? CloneCollectedData(data)
                : CreatePlaceholderData(mapping))
            .ToList();

        var route = snapshot.FindRoute(channel.Id);
        var version = ChannelConfigurationVersion.Compute(channelCopy);
        var package = new SendPackage
        {
            Channel = channelCopy,
            ChannelVersion = route?.Version ?? version,
            ChannelGeneration = route?.Generation ?? 0,
            DataList = channelData,
            Mappings = enabledMappings
        };

        using var channelLock = await _channelIngressLocks.LockAsync(channel.Id, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        // 路由快照在 Dispatch 开始时固定代际；进入线性化边界后不得把旧样本改绑当前代际。
        var currentSnapshot = Volatile.Read(ref _channelCache);
        var currentChannel = currentSnapshot.Find(channel.Id);
        var currentRoute = currentSnapshot.FindRoute(channel.Id);
        if (currentChannel is null ||
            route is null ||
            currentRoute is null ||
            !string.Equals(ChannelConfigurationVersion.Compute(currentChannel), version, StringComparison.Ordinal) ||
            !string.Equals(route.Version, currentRoute.Version, StringComparison.Ordinal) ||
            route.Generation != currentRoute.Generation)
            return new IngressResult(channel.Id, IngressStatus.Rejected, package.MessageId, "通道配置代际已变更，旧路由快照未重新绑定");

        if (route.Generation <= 0 ||
            !_activeChannelGenerations.TryGetValue(channel.Id, out var activeGeneration) ||
            !string.Equals(activeGeneration.Version, route.Version, StringComparison.Ordinal) ||
            activeGeneration.Generation != route.Generation)
        {
            // 缓存中出现新启用的通道时，先启动它的运行时；本次快照明确拒绝并由后续快照接收。
            ScheduleChannelInitialization(channel.Id);
            return new IngressResult(channel.Id, IngressStatus.Rejected, package.MessageId, "通道运行时正在初始化");
        }

        if (channel.EnableOfflineStorage)
        {
            var capability = ChannelCapabilityValidator.Validate(channel);
            if (!capability.IsSupported)
            {
                _channelCapabilityErrors[channel.Id] = capability;
                return new IngressResult(channel.Id, IngressStatus.Rejected, package.MessageId,
                    $"{capability.ErrorCode}: {capability.ErrorMessage}");
            }

            var createdAt = _timeProvider.GetUtcNow();
            var ttlHours = Math.Clamp(_reliableQueueOptions.MessageTtlHours, 1, 8760);
            var queuedMessage = new ReliableQueueMessage
            {
                MessageId = package.MessageId,
                ChannelId = channel.Id,
                ChannelVersion = route.Version,
                ChannelGeneration = route.Generation,
                Payload = JsonSerializer.Serialize(channelData.Select(ReliableTelemetrySample.From)),
                CreatedAt = createdAt,
                ExpiresAt = createdAt.AddHours(ttlHours)
            };

            try
            {
                var maxBytes = Math.Max(1, _reliableQueueOptions.MaxStorageBytes);
                var retention = TimeSpan.FromDays(Math.Clamp(_reliableQueueOptions.TerminalRetentionDays, 1, 365));
                var queued = await _reliableMessageStore.EnqueueAsync(queuedMessage, maxBytes, retention, cancellationToken);
                if (!queued)
                {
                    _logger.LogError("通道 [{ChannelName}] 可靠队列已达到磁盘配额，消息 {MessageId} 未发送", channel.Name, package.MessageId);
                    return new IngressResult(channel.Id, IngressStatus.Rejected, package.MessageId, "可靠队列磁盘配额已满");
                }
                if (!_runtimes.ContainsKey(channel.Id))
                    ScheduleChannelInitialization(channel.Id);
                return new IngressResult(channel.Id, IngressStatus.Accepted, package.MessageId);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (StaleReliableMessageGenerationException exception)
            {
                _logger.LogInformation(exception, "通道 [{ChannelName}] 丢弃已失效路由代际的可靠消息 {MessageId}", channel.Name, package.MessageId);
                return new IngressResult(channel.Id, IngressStatus.Rejected, package.MessageId, "通道配置代际已变更，旧路由快照未入队");
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "通道 [{ChannelName}] 持久化可靠消息失败；为避免未持久化发送，本条数据不会下发", channel.Name);
                return new IngressResult(channel.Id, IngressStatus.Rejected, package.MessageId, "可靠消息持久化失败，消息未接受");
            }
        }

        if (!_runtimes.TryGetValue(channel.Id, out var runtime))
        {
            ScheduleChannelInitialization(channel.Id);
            return new IngressResult(channel.Id, IngressStatus.Rejected, package.MessageId, "通道发送运行时未就绪");
        }

        if (!runtime.TryEnqueue(package, out var droppedCount, out var coalesced))
        {
            _logger.LogDebug("通道 [{ChannelName}] 已停止，跳过本次数据快照", channel.Name);
            return new IngressResult(channel.Id, IngressStatus.Rejected, package.MessageId, "通道正在停止，未接受本次快照");
        }

        if (droppedCount > 0 && (droppedCount == 1 || droppedCount % 1000 == 0))
            _logger.LogWarning("通道 [{ChannelName}] 最新值队列已满，累计替换 {DroppedCount} 个待发送快照", channel.Name, droppedCount);
        return new IngressResult(channel.Id, coalesced ? IngressStatus.Coalesced : IngressStatus.Accepted, package.MessageId);
    }

    private bool TryEnterIngress()
    {
        lock (_disposeSync)
        {
            if (_disposed != 0)
                return false;
            if (_activeIngress++ == 0)
                _ingressDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return true;
        }
    }

    private void ExitIngress()
    {
        TaskCompletionSource? drained = null;
        lock (_disposeSync)
        {
            if (--_activeIngress == 0)
                drained = _ingressDrained;
        }
        drained?.TrySetResult();
    }

    private static TaskCompletionSource CompletedSignal()
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        signal.TrySetResult();
        return signal;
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
                _activeChannelGenerations.TryRemove(channelId, out _);
                RemoveChannelFromCache(channelId);
                _channelInitializationRetryAfter.TryRemove(channelId, out _);
                _logger.LogWarning("启用通道失败：通道 ID={ChannelId} 不存在或未启用", channelId);
                return;
            }

            await StopChannelRuntimeLockedAsync(channelId);
            ISendStrategy? ownedStrategy = null;
            ChannelSendRuntime? candidateRuntime = null;
            try
            {
                ownedStrategy = await CreateStrategyAsync(channel, cancellationToken);
                var version = ChannelConfigurationVersion.Compute(channel);
                using var ingressLock = await _channelIngressLocks.LockAsync(channelId, cancellationToken);
                var generation = await _reliableMessageStore.ActivateChannelGenerationAsync(channelId, version, cancellationToken);
                _activeChannelGenerations[channelId] = new ActiveChannelGeneration(version, generation);
                ReplaceChannelCache(channel);

                candidateRuntime = CreateChannelSendRuntime(channel, ownedStrategy, generation);
                ownedStrategy = null; // Worker 创建成功后由候选 Runtime 单独拥有策略。
                if (!TryRegisterRuntime(channel.Id, candidateRuntime))
                    throw new ObjectDisposedException(nameof(DataSendService), "关闭屏障已阻止发送 Runtime 注册。");

                candidateRuntime = null; // 注册表接管 Runtime；失败路径不得再次直接释放策略。
                _logger.LogInformation("发送通道已启用：{ChannelName} (ID={Id})", channel.Name, channelId);
            }
            catch (Exception initializationException)
            {
                _channelInitializationRetryAfter[channelId] = _timeProvider.GetUtcNow().AddSeconds(5);
                var cleanupException = await ReleaseUnownedInitializationResourcesAsync(
                    ownedStrategy,
                    candidateRuntime,
                    channelId).ConfigureAwait(false);
                if (cleanupException is not null)
                    throw new AggregateException("发送通道初始化失败，且初始化资源清理未能完整完成。", initializationException, cleanupException);

                ExceptionDispatchInfo.Capture(initializationException).Throw();
                throw;
            }
            _channelInitializationRetryAfter.TryRemove(channelId, out _);
        }
        finally
        {
            lock (_disposeSync)
                _initializingChannelIds.Remove(channelId);
        }
    }

    private void ScheduleChannelInitialization(int channelId, bool forceReinitialize = false)
    {
        if (_channelInitializationRetryAfter.TryGetValue(channelId, out var retryAfter) &&
            retryAfter > _timeProvider.GetUtcNow())
            return;

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_disposeSync)
        {
            // 在关闭屏障下登记后台任务，确保关闭快照不会漏掉已获准启动的初始化。
            if (_disposed != 0 || !_scheduledChannelInitializations.TryAdd(channelId, completion.Task))
                return;
        }

        var lifetimeToken = _serviceLifetimeCancellation.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await InitializeChannelRuntimeAsync(channelId, lifetimeToken, onlyIfMissing: !forceReinitialize);
            }
            catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
            {
                // Service shutdown cancels any deferred connection attempts.
            }
            catch (Exception ex)
            {
                _channelInitializationLastError[channelId] = SanitizeChannelError(ex.Message);
                _channelInitializationRetryAfter[channelId] = _timeProvider.GetUtcNow().AddSeconds(5);
                _logger.LogError(ex, "后台初始化发送通道 ID={ChannelId} 失败；5 秒后可重试", channelId);
            }
            finally
            {
                _scheduledChannelInitializations.TryRemove(new KeyValuePair<int, Task>(channelId, completion.Task));
                completion.TrySetResult();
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
            _channelInitializationLastError.TryRemove(channelId, out _);
            _channelInitializationRetryAfter.TryRemove(channelId, out _);
            return true;
        }
    }

    /// <summary>清理初始化错误中的凭证字段后再向通道状态接口公开。</summary>
    private static string SanitizeChannelError(string error)
    {
        var sanitized = System.Text.RegularExpressions.Regex.Replace(
            error,
            "(?i)(password|token|authorization|secret)(\\s*[:=]\\s*)(?:bearer\\s+)?[^&\\s,;]+",
            "$1$2[redacted]");
        return sanitized.Length <= 500 ? sanitized : sanitized[..500];
    }

    private ChannelSendRuntime CreateChannelSendRuntime(Channel channel, ISendStrategy strategy, long channelGeneration)
    {
        var channelCopy = ChannelSnapshot.Copy(channel);
        return new(channelCopy.Id, channelCopy.Name, strategy, _logger, channelCopy.SendIntervalMs, channelCopy.SendTimeoutMs,
            _sendConcurrencyLimiter, _timeProvider, channelCopy, channelCopy.EnableOfflineStorage,
            ChannelConfigurationVersion.Compute(channelCopy), _reliableMessageStore, _reliableQueueOptions, channelGeneration,
            _sendOptions.PermitWaitTimeoutMs, _sendOptions.DriverExitGraceMs);
    }

    /// <summary>
    /// 清理指定通道中不再有效的可靠发送消息。
    /// </summary>
    public Task ExpireReliableQueueForChannelAsync(int channelId, CancellationToken cancellationToken = default) =>
        _reliableMessageStore.ExpireChannelAsync(channelId, "Channel was deleted", cancellationToken);

    /// <summary>
    /// 读取可靠发送队列的积压和终态消息统计。
    /// </summary>
    public async Task<ReliableQueueStatistics> GetReliableQueueStatisticsAsync(CancellationToken cancellationToken = default)
    {
        var statistics = await _reliableMessageStore.GetStatisticsAsync(cancellationToken).ConfigureAwait(false);
        return UpdateReliableQueueMetrics(statistics);
    }

    private ReliableQueueStatistics UpdateReliableQueueMetrics(ReliableQueueStatistics statistics)
    {
        statistics = statistics with { StorageQuotaBytes = Math.Max(0, _reliableQueueOptions.MaxStorageBytes) };
        GatewayInstrumentation.UpdateQueue(
            statistics.PendingCount + statistics.SendingCount + statistics.RetryCount,
            statistics.OldestPendingAgeSeconds,
            statistics.StorageBytes,
            statistics.StorageQuotaBytes);
        return statistics;
    }

    private async Task MaintainReliableQueueAsync()
    {
        var intervalMinutes = Math.Clamp(_reliableQueueOptions.MaintenanceIntervalMinutes, 1, 1440);
        var checkpointMinutes = Math.Clamp(_reliableQueueOptions.CheckpointIntervalMinutes, intervalMinutes, 10080);
        var nextMaintenanceAt = _timeProvider.GetUtcNow().AddMinutes(intervalMinutes);
        var nextCheckpointAt = _timeProvider.GetUtcNow().AddMinutes(checkpointMinutes);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), _timeProvider);

        try
        {
            while (await timer.WaitForNextTickAsync(_serviceLifetimeCancellation.Token))
            {
                await SuperviseChannelRuntimesAsync().ConfigureAwait(false);
                var now = _timeProvider.GetUtcNow();
                if (now < nextMaintenanceAt)
                    continue;

                try
                {
                    var retention = TimeSpan.FromDays(Math.Clamp(_reliableQueueOptions.TerminalRetentionDays, 1, 365));
                    await _reliableMessageStore.CleanupAsync(now, retention, _serviceLifetimeCancellation.Token);
                    UpdateReliableQueueMetrics(await _reliableMessageStore.GetStatisticsAsync(_serviceLifetimeCancellation.Token));
                    if (now >= nextCheckpointAt)
                    {
                        await _reliableMessageStore.CheckpointAsync(_serviceLifetimeCancellation.Token);
                        nextCheckpointAt = now.AddMinutes(checkpointMinutes);
                    }
                    nextMaintenanceAt = now.AddMinutes(intervalMinutes);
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

    /// <summary>独立巡检已启用通道，回收真实结束的旧 Worker 并恢复当前配置。</summary>
    private Task SuperviseChannelRuntimesAsync()
    {
        if (IsDisposed)
            return Task.CompletedTask;

        var now = _timeProvider.GetUtcNow();
        foreach (var channel in Volatile.Read(ref _channelCache).Channels)
        {
            if (!channel.IsEnabled)
                continue;

            if (_runtimes.TryGetValue(channel.Id, out var runtime))
            {
                if (runtime.WorkerCompletion.IsCompleted)
                    ScheduleChannelRecovery(channel.Id, runtime);
                continue;
            }

            if (!_channelInitializationRetryAfter.TryGetValue(channel.Id, out var retryAfter) || retryAfter <= now)
                ScheduleChannelInitialization(channel.Id);
        }

        return Task.CompletedTask;
    }

    /// <summary>确认旧 Worker 已完全退出并释放策略后，才按数据库中的启用配置创建新 Runtime。</summary>
    private void ScheduleChannelRecovery(int channelId, ChannelSendRuntime expectedRuntime)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_disposeSync)
        {
            if (_disposed != 0 || !_scheduledChannelInitializations.TryAdd(channelId, completion.Task))
                return;
        }

        var lifetimeToken = _serviceLifetimeCancellation.Token;
        _ = Task.Run(async () =>
        {
            var acquired = false;
            try
            {
                await _channelSupervisorConcurrency.WaitAsync(lifetimeToken).ConfigureAwait(false);
                acquired = true;
                using (await _channelLocks.LockAsync(channelId, lifetimeToken).ConfigureAwait(false))
                {
                    if (IsDisposed ||
                        !_runtimes.TryGetValue(channelId, out var currentRuntime) ||
                        !ReferenceEquals(currentRuntime, expectedRuntime) ||
                        !expectedRuntime.WorkerCompletion.IsCompleted)
                        return;

                    if (_channelInitializationRetryAfter.TryGetValue(channelId, out var retryAfter) &&
                        retryAfter > _timeProvider.GetUtcNow())
                        return;

                    await StopChannelRuntimeLockedAsync(channelId, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }

                if (!IsDisposed)
                {
                    await InitializeChannelRuntimeAsync(channelId, lifetimeToken, onlyIfMissing: true).ConfigureAwait(false);
                    _channelInitializationRetryAfter.TryRemove(channelId, out _);
                }
            }
            catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
            {
                // 关闭发送服务时取消恢复任务，避免迟到 Worker 重新连接。
            }
            catch (Exception exception)
            {
                _channelInitializationLastError[channelId] = SanitizeChannelError(exception.Message);
                _channelInitializationRetryAfter[channelId] = _timeProvider.GetUtcNow().AddSeconds(5);
                _logger.LogError(exception, "通道 ID={ChannelId} 的旧 Worker 清理或恢复失败；保留旧资源并退避重试", channelId);
            }
            finally
            {
                if (acquired)
                    _channelSupervisorConcurrency.Release();
                _scheduledChannelInitializations.TryRemove(new KeyValuePair<int, Task>(channelId, completion.Task));
                completion.TrySetResult();
            }
        });
    }

    private async Task<ChannelCacheSnapshot> GetCachedChannelsAsync(CancellationToken cancellationToken)
    {
        var snapshot = Volatile.Read(ref _channelCache);
        if (_timeProvider.GetUtcNow().UtcDateTime - snapshot.UpdatedAtUtc < _cacheExpiration)
            return snapshot;

        if (snapshot.Version == 0)
        {
            await RefreshChannelsCacheAsync(cancellationToken: cancellationToken);
            return Volatile.Read(ref _channelCache);
        }

        ScheduleCacheRefresh();
        return snapshot;
    }

    private async Task RefreshChannelsCacheAsync(bool force = false, CancellationToken cancellationToken = default)
    {
        await _cacheRefreshLock.WaitAsync(cancellationToken);
        try
        {
            var observedSnapshot = Volatile.Read(ref _channelCache);
            if (!force && _timeProvider.GetUtcNow().UtcDateTime - observedSnapshot.UpdatedAtUtc < _cacheExpiration)
                return;

            int[] enabledChannelIds;
            using (var scope = _serviceProvider.CreateScope())
            {
                var channelRepository = scope.ServiceProvider.GetRequiredService<IChannelRepository>();
                enabledChannelIds = (await channelRepository.GetEnabledAsync()).Select(channel => channel.Id).ToArray();
            }

            var channelIds = observedSnapshot.Channels.Select(channel => channel.Id)
                .Concat(enabledChannelIds)
                .Distinct()
                .ToArray();
            var anyChannelRefreshFailed = 0;
            using var refreshConcurrency = new SemaphoreSlim(Math.Clamp(_sendOptions.MaxConcurrentChannels, 1, 8));
            await Task.WhenAll(channelIds.Select(async channelId =>
            {
                await refreshConcurrency.WaitAsync(cancellationToken);
                try
                {
                    await RefreshSingleChannelCacheAsync(channelId, force, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    Interlocked.Exchange(ref anyChannelRefreshFailed, 1);
                    _logger.LogWarning(exception, "刷新通道 ID={ChannelId} 的已提交路由失败；保留该通道最近一次有效快照", channelId);
                }
                finally
                {
                    refreshConcurrency.Release();
                }
            }));

            // 仅在所有分通道查询成功后推进全局新鲜时间；失败通道必须保持过期以便下次重试。
            if (Volatile.Read(ref anyChannelRefreshFailed) == 0)
            {
                lock (_cacheSync)
                {
                    var currentSnapshot = Volatile.Read(ref _channelCache);
                    Volatile.Write(ref _channelCache,
                        CreateChannelCacheSnapshot(currentSnapshot.Channels, _timeProvider.GetUtcNow().UtcDateTime, currentSnapshot.Version + 1));
                }
            }
        }
        finally
        {
            _cacheRefreshLock.Release();
        }
    }

    /// <summary>在单个通道入口边界发布最新路由，禁止全量刷新同时持有多个通道锁。</summary>
    private async Task RefreshSingleChannelCacheAsync(int channelId, bool invalidateBeforeRead, CancellationToken cancellationToken)
    {
        // 生命周期锁协调配置修改；数据库查询不占用 ingress 锁，其他通道可继续接收数据。
        using var channelLock = await _channelLocks.LockAsync(channelId, cancellationToken);
        var channelBeforeRead = Volatile.Read(ref _channelCache).Find(channelId);
        if (invalidateBeforeRead)
        {
            using var closingIngress = await _channelIngressLocks.LockAsync(channelId, cancellationToken);
            RemoveChannelFromCache(channelId);
        }

        using var scope = _serviceProvider.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IChannelRepository>();
        var latestChannel = await repository.GetByIdForRoutingAsync(channelId, cancellationToken);
        using var ingressLock = await _channelIngressLocks.LockAsync(channelId, cancellationToken);
        var currentChannel = channelBeforeRead ?? Volatile.Read(ref _channelCache).Find(channelId);

        if (latestChannel is null || !latestChannel.IsEnabled)
        {
            if (currentChannel is not null)
                RemoveChannelFromCache(channelId);
            if (_runtimes.ContainsKey(channelId))
                ScheduleChannelInitialization(channelId, forceReinitialize: true);
            return;
        }

        latestChannel = ChannelSnapshot.Copy(latestChannel);
        var capability = ChannelCapabilityValidator.Validate(latestChannel);
        if (!capability.IsSupported)
        {
            _channelCapabilityErrors[channelId] = capability;
            _activeChannelGenerations.TryRemove(channelId, out _);
            RemoveChannelFromCache(channelId);
            _channelInitializationRetryAfter.TryRemove(channelId, out _);
            if (_runtimes.ContainsKey(channelId))
                await StopChannelRuntimeLockedAsync(channelId);
            _logger.LogError("通道 [{ChannelId}] 配置不具备可靠发送确认能力，已暂停入队及投递：{Reason}",
                channelId, capability.ErrorMessage);
            return;
        }

        _channelCapabilityErrors.TryRemove(channelId, out _);
        var latestVersion = ChannelConfigurationVersion.Compute(latestChannel);
        var changed = currentChannel is null ||
                      !string.Equals(ChannelConfigurationVersion.Compute(currentChannel), latestVersion, StringComparison.Ordinal);
        if (changed)
        {
            // 每次观察到已提交配置变化都推进持久代际；即使配置从 A 经 B 又回到 A，也不能复用旧 A 的消息路由。
            var generation = await _reliableMessageStore.ActivateChannelGenerationAsync(channelId, latestVersion, cancellationToken);
            _activeChannelGenerations[channelId] = new ActiveChannelGeneration(latestVersion, generation);
        }
        ReplaceChannelCache(latestChannel);

        if (changed)
            ScheduleChannelInitialization(channelId, forceReinitialize: _runtimes.ContainsKey(channelId));
        else if (!_runtimes.ContainsKey(channelId))
            ScheduleChannelInitialization(channelId);
    }

    /// <summary>让过期缓存在后台按通道更新，避免慢配置查询拖住其他通道的发送入口。</summary>
    private void ScheduleCacheRefresh()
    {
        lock (_disposeSync)
        {
            if (_disposed != 0 || _cacheRefreshTask is { IsCompleted: false })
                return;

            var lifetimeToken = _serviceLifetimeCancellation.Token;
            _cacheRefreshTask = Task.Run(async () =>
            {
                try
                {
                    await RefreshChannelsCacheAsync(cancellationToken: lifetimeToken);
                }
                catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
                {
                    // 关闭发送服务时取消补偿刷新，避免迟到配置重新创建 Worker。
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception, "后台刷新发送通道路由失败；继续使用最近一次有效快照");
                }
            });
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
                CreateChannelCacheSnapshot(channels, currentSnapshot.UpdatedAtUtc, currentSnapshot.Version + 1));
        }
    }

    /// <summary>在线程已持有该通道入口锁时发布新配置快照，作为入队与代际切换的线性化边界。</summary>
    private void ReplaceChannelCache(Channel channel)
    {
        lock (_cacheSync)
        {
            var currentSnapshot = Volatile.Read(ref _channelCache);
            var replaced = false;
            var channels = currentSnapshot.Channels.Select(existing =>
            {
                if (existing.Id != channel.Id)
                    return existing;

                replaced = true;
                return channel;
            }).ToList();
            if (!replaced)
                channels.Add(channel);

            Volatile.Write(ref _channelCache,
                CreateChannelCacheSnapshot(channels.ToArray(), DateTime.UtcNow, currentSnapshot.Version + 1));
        }
    }

    /// <summary>发布不持有 EF 实体的配置快照，并在同一入口线性化边界固定每条路由的代际。</summary>
    private ChannelCacheSnapshot CreateChannelCacheSnapshot(Channel[] channels, DateTime updatedAtUtc, long version)
    {
        var copies = channels.Select(ChannelSnapshot.Copy).ToArray();
        var routes = copies.ToDictionary(
            channel => channel.Id,
            channel =>
            {
                var configurationVersion = ChannelConfigurationVersion.Compute(channel);
                var generation = _activeChannelGenerations.TryGetValue(channel.Id, out var active) &&
                                 string.Equals(active.Version, configurationVersion, StringComparison.Ordinal)
                    ? active.Generation
                    : 0;
                return new ChannelRouteGeneration(configurationVersion, generation);
            });
        return new ChannelCacheSnapshot(copies, routes, updatedAtUtc, version);
    }

    private async Task StopChannelRuntimeLockedAsync(int channelId, TimeSpan? stopTimeout = null)
    {
        if (!_runtimes.TryGetValue(channelId, out var runtime))
            return;

        try
        {
            // 仅在旧 Worker 已退出且策略资源确认释放后，才把注册项交给新 Runtime。
            var result = await runtime.StopAsync(stopTimeout ?? TimeSpan.FromSeconds(30));
            if (!result.CanRestart)
                throw new InvalidOperationException(
                    $"通道 [{channelId}] 仍未满足安全重启条件。",
                    result.CleanupError ?? result.WorkerError);
            if (result.WorkerError is not null)
                _logger.LogWarning(result.WorkerError, "通道 [{ChannelId}] Worker 已异常结束，但资源已释放，允许安全恢复", channelId);
            _runtimes.TryRemove(new KeyValuePair<int, ChannelSendRuntime>(channelId, runtime));
        }
        catch (TimeoutException exception)
        {
            var stopCompletion = runtime.GetStopCompletionTask();
            TrackDeferredCleanup(
                stopCompletion,
                $"关闭中的通道 Runtime ID={channelId}",
                async () =>
                {
                    var result = await stopCompletion.ConfigureAwait(false);
                    if (!result.CanRestart)
                        throw new InvalidOperationException($"通道 [{channelId}] 延迟停止后仍未释放资源。", result.CleanupError ?? result.WorkerError);
                    if (result.WorkerError is not null)
                        _logger.LogWarning(result.WorkerError, "通道 [{ChannelId}] 延迟停止后资源已释放，可继续恢复", channelId);
                    _runtimes.TryRemove(new KeyValuePair<int, ChannelSendRuntime>(channelId, runtime));
                });
            _logger.LogError(exception, "通道 [{ChannelId}] 停止等待超时；后台保留真实 Worker 和 Runtime 所有权，完成后再回收注册项", channelId);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "停止通道 [{ChannelId}] 发送 Worker 时发生错误", channelId);
            throw;
        }
    }

    private async Task<ISendStrategy> CreateStrategyAsync(Channel channel, CancellationToken cancellationToken)
    {
        var capability = ChannelCapabilityValidator.Validate(channel);
        if (!capability.IsSupported)
            throw new InvalidOperationException($"{capability.ErrorCode}: {capability.ErrorMessage}");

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
        catch (Exception initializationException)
        {
            var cleanupException = await ReleaseUnownedStrategyAsync(strategy, channel.Id).ConfigureAwait(false);
            if (cleanupException is not null)
                throw new AggregateException("发送策略初始化失败，且策略资源清理也失败。", initializationException, cleanupException);
            ExceptionDispatchInfo.Capture(initializationException).Throw();
            throw;
        }
    }

    /// <summary>按资源当前所有者清理初始化失败对象，并在清理超时时继续跟踪真实任务。</summary>
    private async Task<Exception?> ReleaseUnownedInitializationResourcesAsync(
        ISendStrategy? strategy,
        ChannelSendRuntime? runtime,
        int channelId)
    {
        if (runtime is not null)
        {
            try
            {
                var result = await runtime.StopAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                if (!result.CanRestart)
                    return new InvalidOperationException($"未注册通道 Runtime ID={channelId} 仍持有资源。", result.CleanupError ?? result.WorkerError);
                return null;
            }
            catch (TimeoutException exception)
            {
                var stopCompletion = runtime.GetStopCompletionTask();
                TrackDeferredCleanup(
                    stopCompletion,
                    $"未注册通道 Runtime ID={channelId}",
                    async () =>
                    {
                        var result = await stopCompletion.ConfigureAwait(false);
                        if (!result.CanRestart)
                            throw new InvalidOperationException($"未注册通道 Runtime ID={channelId} 延迟停止后仍持有资源。", result.CleanupError ?? result.WorkerError);
                    });
                return exception;
            }
            catch (Exception exception)
            {
                return exception;
            }
        }

        return strategy is null ? null : await ReleaseUnownedStrategyAsync(strategy, channelId).ConfigureAwait(false);
    }

    /// <summary>释放尚未移交给 Runtime 的策略；超时只结束本次等待，不放弃真实释放任务。</summary>
    private async Task<Exception?> ReleaseUnownedStrategyAsync(ISendStrategy strategy, int channelId)
    {
        Task releaseTask;
        try
        {
            releaseTask = strategy.DisposeAsync();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "创建发送策略清理任务失败，通道 ID={ChannelId}", channelId);
            return exception;
        }

        try
        {
            await releaseTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            return null;
        }
        catch (TimeoutException exception)
        {
            TrackDeferredCleanup(releaseTask, $"未移交通道策略 ID={channelId}");
            return exception;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "释放未移交的发送策略失败，通道 ID={ChannelId}", channelId);
            return exception;
        }
    }

    /// <summary>持有迟到清理任务直到结束，并观察其异常，避免后台资源失去所有权。</summary>
    private void TrackDeferredCleanup(Task task, string resourceDescription, Func<Task>? observeResult = null)
    {
        var cleanupId = Interlocked.Increment(ref _nextDeferredCleanupId);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _deferredCleanupTasks[cleanupId] = completion.Task;
        _ = ObserveDeferredCleanupAsync(task, observeResult, resourceDescription, cleanupId, completion);
    }

    private async Task ObserveDeferredCleanupAsync(
        Task task,
        Func<Task>? observeResult,
        string resourceDescription,
        long cleanupId,
        TaskCompletionSource completion)
    {
        try
        {
            if (observeResult is null)
                await task.ConfigureAwait(false);
            else
                await observeResult().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogCritical(exception, "迟到清理任务失败，资源仍需人工检查：{ResourceDescription}", resourceDescription);
        }
        finally
        {
            _deferredCleanupTasks.TryRemove(cleanupId, out _);
            completion.TrySetResult();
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

    /// <summary>
    /// 停止并释放所有发送通道运行时及其网络资源。
    /// </summary>
    public async Task DisposeAllAsync(
        ShutdownDeadline? shutdownDeadline = null,
        CancellationToken cancellationToken = default)
    {
        shutdownDeadline ??= new ShutdownDeadline(TimeSpan.FromMinutes(30));
        var shutdownStartedAt = _timeProvider.GetTimestamp();
        var shutdownFailures = new List<Exception>();
        var ownsDisposal = false;
        int[] channelIds;
        Task[] scheduledInitializations;
        lock (_disposeSync)
        {
            if (_disposed == 0)
            {
                _disposed = 1;
                ownsDisposal = true;
                _disposeDeadline = shutdownDeadline;
                channelIds = _runtimes.Keys
                    .Concat(Volatile.Read(ref _channelCache).Channels.Select(channel => channel.Id))
                    .Concat(_initializingChannelIds)
                    .Concat(_scheduledChannelInitializations.Keys)
                    .Distinct()
                    .ToArray();
                scheduledInitializations = _scheduledChannelInitializations.Values
                    .Append(_cacheRefreshTask)
                    .Where(task => task is not null)
                    .Cast<Task>()
                    .ToArray();
            }
            else
            {
                shutdownDeadline = _disposeDeadline ?? shutdownDeadline;
                channelIds = [];
                scheduledInitializations = [];
            }
        }

        if (!ownsDisposal)
        {
            await _disposeCompletion.Task.WaitAsync(shutdownDeadline.Remaining, cancellationToken).ConfigureAwait(false);
            return;
        }

        using var deadlineCancellation = new CancellationTokenSource(shutdownDeadline.Remaining);
        var shutdownToken = deadlineCancellation.Token;
        try
        {
            Task producersDrained;
            lock (_disposeSync)
                producersDrained = _activeIngress == 0 ? Task.CompletedTask : _ingressDrained.Task;
            try
            {
                await producersDrained.WaitAsync(shutdownDeadline.Limit(TimeSpan.FromSeconds(30)), shutdownToken).ConfigureAwait(false);
            }
            catch (TimeoutException exception)
            {
                shutdownFailures.Add(new TimeoutException($"仍有 {_activeIngress} 个发送入口未退出。", exception));
                _logger.LogError(exception, "发送入口在 30 秒内未完全排空；继续清理不依赖入口完成的资源");
            }
            catch (OperationCanceledException exception) when (deadlineCancellation.IsCancellationRequested)
            {
                shutdownFailures.Add(new TimeoutException("发送入口排空时全局关机预算已耗尽。", exception));
                _logger.LogError(exception, "全局关闭预算耗尽时仍有发送入口未退出；继续记录其真实资源所有权");
            }

            _serviceLifetimeCancellation.Cancel();
            if (scheduledInitializations.Length > 0)
            {
                try
                {
                    // 初始化可能持有通道锁或访问持久队列；先等待取消收敛，再清理队列存储。
                    await Task.WhenAll(scheduledInitializations)
                        .WaitAsync(shutdownDeadline.Limit(TimeSpan.FromSeconds(10)), shutdownToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    shutdownFailures.Add(exception);
                    _logger.LogError(exception, "后台发送通道初始化未能在关闭预算内退出");
                }
            }

            using (var stopConcurrency = new SemaphoreSlim(Math.Clamp(_sendOptions.MaxConcurrentChannels, 1, 8)))
            {
                var stopTasks = channelIds.Select(async channelId =>
                {
                    var acquired = false;
                    try
                    {
                        await stopConcurrency.WaitAsync(shutdownToken).ConfigureAwait(false);
                        acquired = true;
                        var stopTimeout = shutdownDeadline.Limit(TimeSpan.FromSeconds(35));
                        if (stopTimeout <= TimeSpan.Zero)
                            throw new TimeoutException("通道停止时全局关机预算已耗尽。");
                        await StopChannelRuntimeAsync(channelId, shutdownToken, stopTimeout).ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        lock (shutdownFailures)
                            shutdownFailures.Add(exception);
                        _logger.LogError(exception, "发送通道 ID={ChannelId} 未能在关闭预算内完成停止；其资源保持隔离", channelId);
                    }
                    finally
                    {
                        if (acquired)
                            stopConcurrency.Release();
                    }
                }).ToArray();

                await Task.WhenAll(stopTasks).ConfigureAwait(false);
            }

            try
            {
                await _queueMaintenanceTask.WaitAsync(shutdownDeadline.Limit(TimeSpan.FromSeconds(10)), shutdownToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                shutdownFailures.Add(exception);
                _logger.LogError(exception, "可靠队列维护任务未能在关闭预算内结束");
            }

            var deferredCleanupTasks = _deferredCleanupTasks.Values.ToArray();
            if (deferredCleanupTasks.Length > 0)
            {
                try
                {
                    await Task.WhenAll(deferredCleanupTasks)
                        .WaitAsync(shutdownDeadline.Limit(TimeSpan.FromSeconds(10)), shutdownToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    shutdownFailures.Add(exception);
                    _logger.LogError(exception, "迟到资源清理未能在关闭预算内完成");
                }
            }

            bool ingressStopped;
            int activeInitializations;
            lock (_disposeSync)
            {
                ingressStopped = _activeIngress == 0;
                activeInitializations = _initializingChannelIds.Count;
            }
            activeInitializations += _scheduledChannelInitializations.Count;
            var maintenanceStopped = _queueMaintenanceTask.IsCompleted;
            var storageWritersStopped = ingressStopped && maintenanceStopped && _runtimes.IsEmpty &&
                                        activeInitializations == 0 && _deferredCleanupTasks.IsEmpty;
            if (storageWritersStopped)
            {
                var retention = TimeSpan.FromDays(Math.Clamp(_reliableQueueOptions.TerminalRetentionDays, 1, 365));
                try
                {
                    await _reliableMessageStore.CleanupAsync(_timeProvider.GetUtcNow(), retention, shutdownToken)
                        .WaitAsync(shutdownDeadline.Limit(TimeSpan.FromSeconds(10)), shutdownToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    shutdownFailures.Add(exception);
                    _logger.LogError(exception, "可靠队列关闭清理失败");
                }

                try
                {
                    await _reliableMessageStore.CheckpointAsync(shutdownToken)
                        .WaitAsync(shutdownDeadline.Limit(TimeSpan.FromSeconds(10)), shutdownToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    shutdownFailures.Add(exception);
                    _logger.LogError(exception, "可靠队列关闭 checkpoint 失败");
                }
            }
            else
            {
                shutdownFailures.Add(new InvalidOperationException(
                    $"可靠队列关闭清理与 checkpoint 已延后：入口已排空={ingressStopped}，维护任务已停止={maintenanceStopped}，活动运行通道={_runtimes.Count}，初始化任务={activeInitializations}。"));
                _logger.LogError(
                    "可靠队列关闭清理和 checkpoint 已延后：入口={IngressDrained}，维护任务={MaintenanceStopped}，运行通道={ActiveRuntimes}，初始化任务={ActiveInitializations}",
                    ingressStopped,
                    maintenanceStopped,
                    _runtimes.Count,
                    activeInitializations);
            }

            // 仍有入口或隔离 Worker 时，SemaphoreSlim 仍可能被使用，不在其所有权未归还时释放。
            if (storageWritersStopped)
            {
                DisposeShutdownPrimitivesOnce();
            }
            else
            {
                ScheduleDeferredShutdownFinalization(producersDrained, scheduledInitializations);
            }

            if (shutdownFailures.Count > 0)
                throw new AggregateException("发送服务关闭存在未完成阶段。", shutdownFailures);
        }
        catch (Exception exception)
        {
            _disposeCompletion.TrySetException(exception);
            throw;
        }
        finally
        {
            GatewayInstrumentation.RecordShutdown(_timeProvider.GetElapsedTime(shutdownStartedAt), shutdownFailures.Count > 0);
        }
        _disposeCompletion.TrySetResult();
    }

    /// <summary>所有迟到写入者和通道清理结束后，在宿主仍运行时安全完成队列清理与资源释放。</summary>
    private void ScheduleDeferredShutdownFinalization(Task producersDrained, Task[] scheduledInitializations)
    {
        lock (_disposeSync)
        {
            if (_deferredShutdownFinalization is not null)
                return;

            _deferredShutdownFinalization = Task.Run(async () =>
            {
                try
                {
                    var owners = scheduledInitializations
                        .Append(producersDrained)
                        .Append(_queueMaintenanceTask)
                        .ToArray();
                    try
                    {
                        await Task.WhenAll(owners).ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        _logger.LogWarning(exception, "迟到的发送关闭任务已结束；继续核验其资源所有权");
                    }

                    var deferredCleanup = _deferredCleanupTasks.Values.ToArray();
                    if (deferredCleanup.Length > 0)
                    {
                        try
                        {
                            await Task.WhenAll(deferredCleanup).ConfigureAwait(false);
                        }
                        catch (Exception exception)
                        {
                            _logger.LogWarning(exception, "迟到 Runtime 清理任务结束时报告失败；继续检查是否仍有资源所有者");
                        }
                    }

                    bool ingressStopped;
                    int activeInitializations;
                    lock (_disposeSync)
                    {
                        ingressStopped = _activeIngress == 0;
                        activeInitializations = _initializingChannelIds.Count + _scheduledChannelInitializations.Count;
                    }

                    if (!ingressStopped ||
                        !_queueMaintenanceTask.IsCompleted ||
                        !_runtimes.IsEmpty ||
                        activeInitializations != 0 ||
                        !_deferredCleanupTasks.IsEmpty)
                    {
                        _logger.LogCritical(
                            "延迟关闭未释放发送资源：入口={Ingress}，维护任务完成={Maintenance}，Runtime={RuntimeCount}，初始化={InitializationCount}，迟到清理={CleanupCount}",
                            _activeIngress,
                            _queueMaintenanceTask.IsCompleted,
                            _runtimes.Count,
                            activeInitializations,
                            _deferredCleanupTasks.Count);
                        return;
                    }

                    var retention = TimeSpan.FromDays(Math.Clamp(_reliableQueueOptions.TerminalRetentionDays, 1, 365));
                    try
                    {
                        await _reliableMessageStore.CleanupAsync(_timeProvider.GetUtcNow(), retention).ConfigureAwait(false);
                        await _reliableMessageStore.CheckpointAsync().ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        _logger.LogError(exception, "迟到关闭确认写入者已停止，但可靠队列清理或 checkpoint 失败");
                    }

                    DisposeShutdownPrimitivesOnce();
                    _logger.LogInformation("发送服务迟到资源已安全清理");
                }
                catch (Exception exception)
                {
                    _logger.LogCritical(exception, "发送服务延迟关闭清理意外失败；资源保持保留");
                }
            });
        }
    }

    /// <summary>确认所有发送入口和 Worker 已退出后，仅释放一次共享并发与生命周期同步对象。</summary>
    private void DisposeShutdownPrimitivesOnce()
    {
        if (Interlocked.Exchange(ref _shutdownPrimitivesDisposed, 1) != 0)
            return;
        _sendConcurrencyLimiter.Dispose();
        _channelSupervisorConcurrency.Dispose();
        _serviceLifetimeCancellation.Dispose();
    }

    private async Task StopChannelRuntimeAsync(
        int channelId,
        CancellationToken cancellationToken = default,
        TimeSpan? stopTimeout = null)
    {
        using var channelLock = await _channelLocks.LockAsync(channelId, cancellationToken);
        await StopChannelRuntimeLockedAsync(channelId, stopTimeout);
    }

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;
/// <summary>
/// 保存发送通道配置缓存及其版本信息，便于发送过程检测配置更新。
/// </summary>

    private sealed record ChannelCacheSnapshot(
        Channel[] Channels,
        IReadOnlyDictionary<int, ChannelRouteGeneration> Routes,
        DateTime UpdatedAtUtc,
        long Version)
    {
        /// <summary>
        /// 从配置快照中查找指定发送通道。
        /// </summary>
        public Channel? Find(int channelId) => Channels.FirstOrDefault(channel => channel.Id == channelId);

        /// <summary>读取路由快照创建时绑定的配置指纹和持久代际。</summary>
        public ChannelRouteGeneration? FindRoute(int channelId) => Routes.GetValueOrDefault(channelId);
    }

    private sealed record ActiveChannelGeneration(string Version, long Generation);
    private sealed record ChannelRouteGeneration(string Version, long Generation);
}
