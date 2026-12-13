// 业务说明：本应用模块编排发送通道的数据路由、排队与协议投递的业务流程，集中执行规则校验并通过抽象接口调用运行能力。
using EdgeGateway.Application.Abstractions.Sending;
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Configuration;
using EdgeGateway.Application.Diagnostics;
using EdgeGateway.Application.Sending.Models;
using EdgeGateway.Domain.Channels;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using ChannelEntity = EdgeGateway.Domain.Channels.Channel;

namespace EdgeGateway.Application.Sending;

/// <summary>分别记录发送循环与策略清理结果，避免历史 Worker 异常阻止已释放资源安全重启。</summary>
internal sealed record ChannelStopResult(
    bool WorkerCompleted,
    bool ResourcesReleased,
    Exception? WorkerError,
    Exception? CleanupError)
{
    public bool CanRestart => WorkerCompleted && ResourcesReleased;
}

/// <summary>
/// 负责发送通道路由、排队和协议投递相关能力，并保持网关内部接口和领域语义一致。
/// Owns one channel's bounded queue and sender loop. When the queue is full, the older pending
/// snapshot is replaced so the worker always sends the freshest available state. A positive
/// interval periodically sends the latest snapshot even when no new snapshot arrives.
/// </summary>
internal sealed class ChannelSendRuntime
{
    private readonly int _channelId;
    private readonly string _channelName;
    private readonly ISendStrategy _strategy;
    private readonly ILogger _logger;
    private readonly int _sendIntervalMs;
    private readonly int _sendTimeoutMs;
    private readonly int _permitWaitTimeoutMs;
    private readonly int _driverExitGraceMs;
    private readonly SemaphoreSlim _sendConcurrencyLimiter;
    private readonly TimeProvider _timeProvider;
    private readonly IReliableMessageStore? _reliableMessageStore;
    private readonly ReliableQueueOptions _reliableQueueOptions;
    private readonly ChannelEntity? _channel;
    private readonly string _channelVersion;
    private readonly long _channelGeneration;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly System.Threading.Channels.Channel<SendPackage> _queue;
    private readonly Task _worker;
    private readonly object _stopSync = new();
    private Task<ChannelStopResult>? _stopTask;
    private long _droppedSnapshots;
    private long _workerRestartCount;
    private int _workerHealthy;
    private int _strategyDisposed;
    private int _strategyResourcesReleased;
    private int _quarantined;
    private long _quarantineStartedAt;
    private int _shutdownDisposed;
    private string? _lastError;
    private long _lastSuccessAtUtcTicks;

    public ChannelSendRuntime(
        int channelId,
        string channelName,
        ISendStrategy strategy,
        ILogger logger,
        int sendIntervalMs,
        int sendTimeoutMs,
        SemaphoreSlim sendConcurrencyLimiter,
        TimeProvider timeProvider,
        ChannelEntity? channel = null,
        bool enableOfflineStorage = false,
        string channelVersion = "",
        IReliableMessageStore? reliableMessageStore = null,
        ReliableQueueOptions? reliableQueueOptions = null,
        long channelGeneration = 1,
        int permitWaitTimeoutMs = 5000,
        int driverExitGraceMs = 2000)
    {
        _channelId = channelId;
        _channelName = channelName;
        _strategy = strategy;
        _logger = logger;
        _sendIntervalMs = Math.Clamp(sendIntervalMs, 0, 3600000);
        _sendTimeoutMs = Math.Clamp(sendTimeoutMs, 100, 120000);
        _permitWaitTimeoutMs = Math.Clamp(permitWaitTimeoutMs, 10, 120000);
        _driverExitGraceMs = Math.Clamp(driverExitGraceMs, 0, 120000);
        _sendConcurrencyLimiter = sendConcurrencyLimiter;
        _timeProvider = timeProvider;
        _channel = channel;
        _channelVersion = channelVersion;
        _channelGeneration = channelGeneration;
        _reliableMessageStore = reliableMessageStore;
        _reliableQueueOptions = reliableQueueOptions ?? new ReliableQueueOptions();
        _queue = System.Threading.Channels.Channel.CreateBounded<SendPackage>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = true,
            AllowSynchronousContinuations = false
        });
        _worker = Task.Run(() => RunWorkerSupervisorAsync(enableOfflineStorage));
    }

    /// <summary>仅当发送循环真实运行且未进入关闭隔离时报告 Worker 健康。</summary>
    public bool IsWorkerHealthy => Volatile.Read(ref _workerHealthy) == 1 &&
                                   !_shutdown.IsCancellationRequested &&
                                   !_worker.IsCompleted &&
                                   Volatile.Read(ref _quarantined) == 0;

    public long WorkerRestartCount => Interlocked.Read(ref _workerRestartCount);

    /// <summary>提供监管服务观察真实发送循环完成状态，禁止用注册表是否含键代替健康检查。</summary>
    public Task WorkerCompletion => _worker;

    /// <summary>标记驱动真实任务未退出或资源清理未完成的隔离状态。</summary>
    public bool IsWorkerQuarantined => Volatile.Read(ref _quarantined) != 0;

    /// <summary>报告发送策略和 Worker 均已完成释放，供管理面区分结束与仍持有资源。</summary>
    public bool ResourcesReleased => _worker.IsCompleted && Volatile.Read(ref _strategyResourcesReleased) == 1;

    /// <summary>返回当前通道配置代际，避免把旧 Worker 状态绑定到新配置。</summary>
    public long Generation => _channelGeneration;

    /// <summary>读取脱敏后的最近发送故障原因。</summary>
    public string? LastError => Volatile.Read(ref _lastError);

    /// <summary>读取最近一次成功发送的 UTC 时间。</summary>
    public DateTimeOffset? LastSuccessAt
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastSuccessAtUtcTicks);
            return ticks <= 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    /// <summary>读取停止任务；尚未开始停止时返回空值。</summary>
    public Task<ChannelStopResult>? StopCompletion
    {
        get
        {
            lock (_stopSync)
                return _stopTask;
        }
    }

    /// <summary>提供可供 API 和健康检查读取的当前工作循环状态。</summary>
    public string WorkerState => IsWorkerQuarantined
        ? "Quarantined"
        : _shutdown.IsCancellationRequested
            ? _worker.IsCompleted ? "Stopped" : "Draining"
            : _worker.IsCompleted
                ? "Faulted"
                : IsWorkerHealthy ? "Running" : "Created";

    /// <summary>透传协议适配器观测到的连接状态，未上报传输状态的协议明确标为未知。</summary>
    public string TransportState => _strategy is ITransportAwareSendStrategy transportAware
        ? transportAware.TransportState
        : "NotReported";

    /// <summary>
    /// 将待发送数据放入通道队列，并返回本次入队造成的丢弃数量。
    /// </summary>
    public bool TryEnqueue(SendPackage package, out long droppedCount, out bool coalesced)
    {
        coalesced = false;
        if (package.ChannelGeneration != _channelGeneration ||
            !string.Equals(package.ChannelVersion, _channelVersion, StringComparison.Ordinal))
        {
            droppedCount = Interlocked.Read(ref _droppedSnapshots);
            return false;
        }

        if (_queue.Writer.TryWrite(package))
        {
            droppedCount = Interlocked.Read(ref _droppedSnapshots);
            return true;
        }

        // The per-channel lifecycle lock serializes producers with stop/reconfigure. The reader
        // may consume concurrently, so a failed TryRead simply means the queue became available.
        var droppedPendingSnapshot = _queue.Reader.TryRead(out _);
        if (droppedPendingSnapshot)
            Interlocked.Increment(ref _droppedSnapshots);

        var enqueued = _queue.Writer.TryWrite(package);
        droppedCount = Interlocked.Read(ref _droppedSnapshots);
        coalesced = enqueued && droppedPendingSnapshot;
        return enqueued;
    }

    /// <summary>
    /// 停止通道队列消费并等待正在处理的发送任务结束。
    /// </summary>
    public async Task<ChannelStopResult> StopAsync(TimeSpan timeout)
    {
        Task<ChannelStopResult> stopTask;
        lock (_stopSync)
            stopTask = _stopTask ??= StopCoreAsync();

        try
        {
            return await stopTask.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // 超时只说明调用方的等待预算用尽；旧 Worker 仍保留连接、许可和注册表所有权。
            if (Interlocked.Exchange(ref _quarantined, 1) == 0)
            {
                Interlocked.Exchange(ref _quarantineStartedAt, System.Diagnostics.Stopwatch.GetTimestamp());
                GatewayInstrumentation.RecordChannelQuarantined();
            }
            throw;
        }
    }

    /// <summary>返回共享停止核心任务，供 Runtime 管理器追踪超时隔离后的迟到清理。</summary>
    public Task<ChannelStopResult> GetStopCompletionTask()
    {
        lock (_stopSync)
            return _stopTask ?? throw new InvalidOperationException("通道停止任务尚未启动。");
    }

    private async Task<ChannelStopResult> StopCoreAsync()
    {
        _queue.Writer.TryComplete();
        _shutdown.Cancel();
        Exception? workerError = null;
        Exception? cleanupError = null;
        try
        {
            try
            {
                await _worker.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
            {
                // 关闭期间由 Runtime 主动取消的 Worker 退出属于预期结果。
            }
            catch (Exception exception)
            {
                workerError = exception;
                _logger.LogError(exception, "通道 [{ChannelName}] Worker 异常退出；继续执行策略清理", _channelName);
            }

            try
            {
                await DisposeStrategyOnceAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                cleanupError = exception;
                _logger.LogError(exception, "通道 [{ChannelName}] 发送策略资源释放失败", _channelName);
            }

            return new ChannelStopResult(
                _worker.IsCompleted,
                ResourcesReleased,
                workerError,
                cleanupError);
        }
        finally
        {
            if (_worker.IsCompleted)
            {
                if (Interlocked.Exchange(ref _shutdownDisposed, 1) == 0)
                    _shutdown.Dispose();
                if (ResourcesReleased && Interlocked.Exchange(ref _quarantined, 0) != 0)
                    GatewayInstrumentation.RecordChannelQuarantineRecovered(
                        System.Diagnostics.Stopwatch.GetElapsedTime(Interlocked.Read(ref _quarantineStartedAt)));
            }
        }
    }

    private async Task DisposeStrategyOnceAsync()
    {
        if (Interlocked.Exchange(ref _strategyDisposed, 1) == 0)
        {
            await _strategy.DisposeAsync().ConfigureAwait(false);
            Volatile.Write(ref _strategyResourcesReleased, 1);
        }
    }

    /// <summary>监视单通道发送循环；意外退出时退避重启，关闭时则立即结束监管任务。</summary>
    private async Task RunWorkerSupervisorAsync(bool reliable)
    {
        var retryDelayMs = 250;
        while (!_shutdown.IsCancellationRequested)
        {
            try
            {
                Volatile.Write(ref _workerHealthy, 1);
                if (reliable)
                    await ProcessReliableQueueAsync().ConfigureAwait(false);
                else
                    await ProcessQueueAsync().ConfigureAwait(false);

                if (_shutdown.IsCancellationRequested)
                    return;

                throw new InvalidOperationException("发送循环在服务仍启用时意外结束。");
            }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                Volatile.Write(ref _workerHealthy, 0);
                Volatile.Write(ref _lastError, SanitizeError(exception.Message));
                if (_shutdown.IsCancellationRequested)
                    return;

                Interlocked.Increment(ref _workerRestartCount);
                GatewayInstrumentation.RecordChannelWorkerRestart();
                _logger.LogError(exception, "通道 [{ChannelName}] Worker 意外退出；将在 {RetryDelayMs}ms 后恢复", _channelName, retryDelayMs);
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(retryDelayMs), _timeProvider, _shutdown.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
                {
                    return;
                }

                retryDelayMs = Math.Min(retryDelayMs * 2, 30000);
            }
        }
    }

    private async Task ProcessQueueAsync()
    {
        DateTimeOffset? lastSendStartedAt = null;
        SendPackage? latestPackage = null;
        SendPackage? lastSentPackage = null;
        Task<bool>? pendingRead = null;

        while (true)
        {
            while (_queue.Reader.TryRead(out var queuedPackage))
                latestPackage = queuedPackage;

            if (_shutdown.IsCancellationRequested)
            {
                if (Volatile.Read(ref _quarantined) != 0)
                {
                    while (_queue.Reader.TryRead(out _))
                        Interlocked.Increment(ref _droppedSnapshots);
                    return;
                }

                if (latestPackage is not null && !ReferenceEquals(latestPackage, lastSentPackage))
                {
                    lastSendStartedAt = await SendPackageAsync(latestPackage, CancellationToken.None).ConfigureAwait(false);
                    lastSentPackage = latestPackage;
                }

                pendingRead ??= _queue.Reader.WaitToReadAsync().AsTask();
                if (!await pendingRead.ConfigureAwait(false))
                    return;

                pendingRead = null;
                continue;
            }

            if (latestPackage is not null &&
                (lastSendStartedAt is null ||
                 (_sendIntervalMs <= 0 && !ReferenceEquals(latestPackage, lastSentPackage))))
            {
                var sendStartedAt = await SendPackageAsync(latestPackage, _shutdown.Token).ConfigureAwait(false);
                if (sendStartedAt.HasValue)
                {
                    lastSendStartedAt = sendStartedAt;
                    lastSentPackage = latestPackage;
                }
                continue;
            }

            if (latestPackage is not null && _sendIntervalMs > 0)
            {
                var nextSendAt = lastSendStartedAt!.Value.AddMilliseconds(_sendIntervalMs);
                var delay = nextSendAt - _timeProvider.GetUtcNow();
                if (delay <= TimeSpan.Zero)
                {
                    var sendStartedAt = await SendPackageAsync(latestPackage, _shutdown.Token).ConfigureAwait(false);
                    if (sendStartedAt.HasValue)
                    {
                        lastSendStartedAt = sendStartedAt;
                        lastSentPackage = latestPackage;
                    }
                    continue;
                }

                pendingRead ??= _queue.Reader.WaitToReadAsync().AsTask();
                var delayTask = Task.Delay(delay, _timeProvider, _shutdown.Token);
                var completedTask = await Task.WhenAny(pendingRead, delayTask).ConfigureAwait(false);
                if (completedTask == pendingRead)
                {
                    if (!await pendingRead.ConfigureAwait(false))
                    {
                        // The channel is closing. Send a final queued snapshot before exiting.
                        while (_queue.Reader.TryRead(out var finalPackage))
                            latestPackage = finalPackage;

                        if (latestPackage is not null && !ReferenceEquals(latestPackage, lastSentPackage))
                            await SendPackageAsync(latestPackage, CancellationToken.None).ConfigureAwait(false);

                        return;
                    }

                    pendingRead = null;
                    continue;
                }

                try
                {
                    await delayTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
                {
                    // StopAsync drains the latest pending snapshot without waiting for its cadence.
                }

                if (!_shutdown.IsCancellationRequested)
                {
                    var sendStartedAt = await SendPackageAsync(latestPackage, _shutdown.Token).ConfigureAwait(false);
                    if (sendStartedAt.HasValue)
                    {
                        lastSendStartedAt = sendStartedAt;
                        lastSentPackage = latestPackage;
                    }
                }

                continue;
            }

            pendingRead ??= _queue.Reader.WaitToReadAsync().AsTask();
            if (!await pendingRead.ConfigureAwait(false))
            {
                if (latestPackage is not null && !ReferenceEquals(latestPackage, lastSentPackage))
                    await SendPackageAsync(latestPackage, CancellationToken.None).ConfigureAwait(false);

                return;
            }

            pendingRead = null;
        }
    }

    private async Task<DateTimeOffset?> SendPackageAsync(SendPackage package, CancellationToken cancellationToken)
    {
        if (!await TryAcquireSendPermitAsync(cancellationToken).ConfigureAwait(false))
            return null;

        GatewayInstrumentation.RecordSendPermitAcquired();
        DateTimeOffset sendStartedAt;
        try
        {
            // 时间源读取也处于许可保护区内，异常时必须经过 finally 归还并发许可。
            sendStartedAt = _timeProvider.GetUtcNow();

            try
            {
                // 驱动的真实 Task 持有全局许可；超时只请求取消，直到该 Task 退出都不归还许可。
                var result = await SendWithDeadlineAsync(package, CancellationToken.None).ConfigureAwait(false);
                if (!result.IsSuccess)
                {
                    Volatile.Write(ref _lastError, SanitizeError(result.ErrorMessage ?? "发送失败"));
                    _logger.LogWarning("通道 [{ChannelName}] 发送失败：{Error}", _channelName, result.ErrorMessage);
                }
                else
                {
                    Volatile.Write(ref _lastError, null);
                    Interlocked.Exchange(ref _lastSuccessAtUtcTicks, DateTimeOffset.UtcNow.Ticks);
                }
            }
            catch (OperationCanceledException ex)
            {
                Volatile.Write(ref _lastError, SanitizeError(ex.Message));
                _logger.LogWarning(ex, "通道 [{ChannelName}] 发送超时（{TimeoutMs}ms）", _channelName, _sendTimeoutMs);
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _lastError, SanitizeError(ex.Message));
                _logger.LogError(ex, "通道 [{ChannelName}] 发送异常 (ID={ChannelId})", _channelName, _channelId);
            }
        }
        finally
        {
            _sendConcurrencyLimiter.Release();
            GatewayInstrumentation.RecordSendPermitReleased();
        }

        return sendStartedAt;
    }

    private async Task<bool> TryAcquireSendPermitAsync(CancellationToken cancellationToken)
    {
        var startedAt = _timeProvider.GetTimestamp();
        try
        {
            var acquired = await _sendConcurrencyLimiter.WaitAsync(
                TimeSpan.FromMilliseconds(_permitWaitTimeoutMs), cancellationToken).ConfigureAwait(false);
            if (!acquired)
                _logger.LogWarning("通道 [{ChannelName}] 等待全局发送许可超时", _channelName);
            return acquired;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            GatewayInstrumentation.RecordSendPermitWait(_timeProvider.GetElapsedTime(startedAt));
        }
    }

    private async Task ProcessReliableQueueAsync()
    {
        if (_reliableMessageStore is null || _channel is null)
        {
            _logger.LogError("通道 [{ChannelName}] 启用了可靠队列，但队列存储或通道配置未注册", _channelName);
            return;
        }

        var pollMs = Math.Clamp(_reliableQueueOptions.PollIntervalMs, 100, 10000);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(pollMs), _timeProvider);
        var leaseSeconds = Math.Max(_reliableQueueOptions.LeaseSeconds, (int)Math.Ceiling(_sendTimeoutMs / 1000d) + 15);
        DateTimeOffset? lastSendStartedAt = null;

        while (!_shutdown.IsCancellationRequested)
        {
            try
            {
                if (_sendIntervalMs > 0 && lastSendStartedAt is not null)
                {
                    var delay = lastSendStartedAt.Value.AddMilliseconds(_sendIntervalMs) - _timeProvider.GetUtcNow();
                    if (delay > TimeSpan.Zero)
                        await Task.Delay(delay, _timeProvider, _shutdown.Token);
                }

                if (_strategy is ITransportAwareSendStrategy transportAware &&
                    !await transportAware.EnsureTransportReadyAsync(_shutdown.Token).ConfigureAwait(false))
                {
                    await timer.WaitForNextTickAsync(_shutdown.Token);
                    continue;
                }

                if (!await TryAcquireSendPermitAsync(_shutdown.Token).ConfigureAwait(false))
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(pollMs), _timeProvider, _shutdown.Token);
                    continue;
                }

                GatewayInstrumentation.RecordSendPermitAcquired();
                ReliableQueueMessage? message = null;
                try
                {
                    var now = _timeProvider.GetUtcNow();
                    message = await _reliableMessageStore.ClaimNextAsync(
                        _channelId,
                        _channelVersion,
                        _channelGeneration,
                        now,
                        now.AddSeconds(Math.Clamp(leaseSeconds, 15, 600)),
                        Math.Clamp(_channel.MaxRetries, 0, 100),
                        _shutdown.Token);
                }
                finally
                {
                    if (message is null)
                    {
                        _sendConcurrencyLimiter.Release();
                        GatewayInstrumentation.RecordSendPermitReleased();
                    }
                }

                if (message is null)
                {
                    await timer.WaitForNextTickAsync(_shutdown.Token);
                    continue;
                }

                try
                {
                    if (!string.Equals(message.ChannelVersion, _channelVersion, StringComparison.Ordinal))
                    {
                        await _reliableMessageStore.MarkExpiredAsync(
                            message,
                            "Channel configuration changed; queued payload was not sent to the new destination",
                            _shutdown.Token);
                        continue;
                    }

                    List<ReliableTelemetrySample>? samples;
                    try
                    {
                        samples = JsonSerializer.Deserialize<List<ReliableTelemetrySample>>(message.Payload);
                    }
                    catch (JsonException exception)
                    {
                        _logger.LogError(exception, "可靠消息 {MessageId} 的负载无法解析，转入终态隔离", message.MessageId);
                        await _reliableMessageStore.MarkExpiredAsync(message, "Stored telemetry payload is invalid", _shutdown.Token);
                        continue;
                    }

                    if (samples is null)
                    {
                        await _reliableMessageStore.MarkExpiredAsync(message, "Stored telemetry payload is empty", _shutdown.Token);
                        continue;
                    }

                    var package = new SendPackage
                    {
                        Channel = _channel,
                        ChannelVersion = _channelVersion,
                        ChannelGeneration = _channelGeneration,
                        MessageId = message.MessageId,
                        DataList = samples.Select(sample => sample.ToCollectedData()).ToList(),
                        Mappings = _channel.DataPointMappings
                    };
                    var attempt = await SendReliablePackageAsync(package, _shutdown.Token);
                    lastSendStartedAt = attempt.StartedAt;
                    if (attempt.Result.IsSuccess)
                    {
                        await _reliableMessageStore.MarkAcknowledgedAsync(
                            message,
                            _timeProvider.GetUtcNow(),
                            _shutdown.Token);
                        continue;
                    }

                    var retryCount = message.RetryCount + (attempt.Result.CountsAsDeliveryAttempt ? 1 : 0);
                    var maxRetries = Math.Clamp(_channel.MaxRetries, 0, 100);
                    if (!attempt.Result.CountsAsDeliveryAttempt)
                        maxRetries = Math.Max(maxRetries, message.RetryCount + 1);
                    var retryAt = _timeProvider.GetUtcNow().Add(GetRetryDelay(retryCount));
                    await _reliableMessageStore.ScheduleRetryAsync(
                        message,
                        retryCount,
                        maxRetries,
                        retryAt,
                        SanitizeError(attempt.Result.ErrorMessage ?? "Delivery failed"),
                        _shutdown.Token);
                }
                finally
                {
                    _sendConcurrencyLimiter.Release();
                    GatewayInstrumentation.RecordSendPermitReleased();
                }
            }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "通道 [{ChannelName}] 读取或更新可靠消息队列失败", _channelName);
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(pollMs), _timeProvider, _shutdown.Token);
                }
                catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
                {
                    return;
                }
            }
        }
    }

    private async Task<(DateTimeOffset StartedAt, SendResult Result)> SendReliablePackageAsync(SendPackage package, CancellationToken shutdownToken)
    {
        var startedAt = _timeProvider.GetUtcNow();
        try
        {
            var result = await SendWithDeadlineAsync(package, shutdownToken).ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                Volatile.Write(ref _lastError, SanitizeError(result.ErrorMessage ?? "发送失败"));
                _logger.LogWarning("可靠消息发送失败，通道 [{ChannelName}]：{Error}", _channelName, result.ErrorMessage);
            }
            else
            {
                Volatile.Write(ref _lastError, null);
                Interlocked.Exchange(ref _lastSuccessAtUtcTicks, DateTimeOffset.UtcNow.Ticks);
            }

            return (startedAt, result);
        }
        catch (OperationCanceledException exception)
        {
            Volatile.Write(ref _lastError, SanitizeError(exception.Message));
            _logger.LogWarning(exception, "可靠消息发送超时，通道 [{ChannelName}]", _channelName);
            return (startedAt, SendResult.Failure("Send timed out"));
        }
        catch (Exception exception)
        {
            Volatile.Write(ref _lastError, SanitizeError(exception.Message));
            _logger.LogError(exception, "可靠消息发送异常，通道 [{ChannelName}]", _channelName);
            return (startedAt, SendResult.Failure(exception.Message));
        }
    }

    /// <summary>用可取消发送期限限制驱动调用，并在其不响应取消时保留许可与连接所有权。</summary>
    private async Task<SendResult> SendWithDeadlineAsync(SendPackage package, CancellationToken callerToken)
    {
        var startedAt = _timeProvider.GetTimestamp();
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(_sendTimeoutMs), _timeProvider);
            using var driverCancellation = CancellationTokenSource.CreateLinkedTokenSource(callerToken, deadline.Token);
            var sendTask = _strategy.SendAsync(package, driverCancellation.Token);
            try
            {
                return await sendTask.WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !sendTask.IsCompleted)
            {
                GatewayInstrumentation.RecordSendTimeout();
                try
                {
                    await sendTask.WaitAsync(
                        TimeSpan.FromMilliseconds(_driverExitGraceMs), _timeProvider, CancellationToken.None).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // 不响应取消的驱动仍在真实占用许可和连接；关闭 Runtime 并隔离，等待 Task 自己结束。
                    if (Interlocked.Exchange(ref _quarantined, 1) == 0)
                    {
                        Interlocked.Exchange(ref _quarantineStartedAt, System.Diagnostics.Stopwatch.GetTimestamp());
                        GatewayInstrumentation.RecordChannelQuarantined();
                    }
                    _queue.Writer.TryComplete();
                    _shutdown.Cancel();
                    _logger.LogCritical(
                        "通道 [{ChannelName}] 驱动超过发送超时和 {GraceMs}ms 退出宽限期仍未结束；保留发送许可并隔离通道",
                        _channelName, _driverExitGraceMs);
                    try
                    {
                        await sendTask.ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        _logger.LogWarning(exception, "被隔离通道 [{ChannelName}] 的迟到发送任务已结束", _channelName);
                    }
                }
                catch (Exception exception)
                {
                    // 任务在宽限期内结束但以异常退出；异常已被观察，发送仍按超时失败处理。
                    _logger.LogWarning(exception, "通道 [{ChannelName}] 驱动在超时取消后退出", _channelName);
                }

                return SendResult.Failure("Send timed out");
            }
        }
        finally
        {
            GatewayInstrumentation.RecordSendDuration(_timeProvider.GetElapsedTime(startedAt));
        }
    }

    private TimeSpan GetRetryDelay(int retryCount)
    {
        var baseDelay = Math.Clamp(_reliableQueueOptions.RetryBaseDelayMs, 100, 60000);
        var maxDelay = Math.Clamp(_reliableQueueOptions.RetryMaxDelayMs, baseDelay, 3600000);
        var exponent = Math.Clamp(retryCount - 1, 0, 20);
        var exponential = Math.Min(maxDelay, baseDelay * Math.Pow(2, exponent));
        var jitter = 0.8 + Random.Shared.NextDouble() * 0.4;
        return TimeSpan.FromMilliseconds(Math.Min(maxDelay, exponential * jitter));
    }

    private static string SanitizeError(string error)
    {
        var sanitized = System.Text.RegularExpressions.Regex.Replace(
            error,
            "(?i)(password|token|authorization|secret)(\\s*[:=]\\s*)(?:bearer\\s+)?[^&\\s,;]+",
            "$1$2[redacted]");
        return sanitized.Length <= 1000 ? sanitized : sanitized[..1000];
    }
}
