// 业务说明：本应用模块编排发送通道的数据路由、排队与协议投递的业务流程，集中执行规则校验并通过抽象接口调用运行能力。
using EdgeGateway.Application.Abstractions.Sending;
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Configuration;
using EdgeGateway.Application.Sending.Models;
using EdgeGateway.Domain.Channels;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using ChannelEntity = EdgeGateway.Domain.Channels.Channel;

namespace EdgeGateway.Application.Sending;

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
    private readonly SemaphoreSlim _sendConcurrencyLimiter;
    private readonly TimeProvider _timeProvider;
    private readonly IReliableMessageStore? _reliableMessageStore;
    private readonly ReliableQueueOptions _reliableQueueOptions;
    private readonly ChannelEntity? _channel;
    private readonly string _channelVersion;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly System.Threading.Channels.Channel<SendPackage> _queue;
    private readonly Task _worker;
    private long _droppedSnapshots;
    private int _strategyDisposed;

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
        ReliableQueueOptions? reliableQueueOptions = null)
    {
        _channelId = channelId;
        _channelName = channelName;
        _strategy = strategy;
        _logger = logger;
        _sendIntervalMs = Math.Clamp(sendIntervalMs, 0, 3600000);
        _sendTimeoutMs = Math.Clamp(sendTimeoutMs, 100, 120000);
        _sendConcurrencyLimiter = sendConcurrencyLimiter;
        _timeProvider = timeProvider;
        _channel = channel;
        _channelVersion = channelVersion;
        _reliableMessageStore = reliableMessageStore;
        _reliableQueueOptions = reliableQueueOptions ?? new ReliableQueueOptions();
        _queue = System.Threading.Channels.Channel.CreateBounded<SendPackage>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = true,
            AllowSynchronousContinuations = false
        });
        _worker = Task.Run(enableOfflineStorage ? ProcessReliableQueueAsync : ProcessQueueAsync);
    }

    /// <summary>
    /// 将待发送数据放入通道队列，并返回本次入队造成的丢弃数量。
    /// </summary>
    public bool TryEnqueue(SendPackage package, out long droppedCount, out bool coalesced)
    {
        coalesced = false;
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
    public async Task StopAsync(TimeSpan timeout)
    {
        _queue.Writer.TryComplete();
        _shutdown.Cancel();
        try
        {
            await _worker.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // 超时只结束当前等待；底层网络调用可能仍在执行，不能并发释放它正在使用的策略。
            _ = DisposeAfterWorkerStopsAsync();
            throw;
        }

        await DisposeStrategyOnceAsync().ConfigureAwait(false);
        _shutdown.Dispose();
    }

    private async Task DisposeAfterWorkerStopsAsync()
    {
        try { await _worker.ConfigureAwait(false); }
        catch (Exception exception) { _logger.LogError(exception, "通道 [{ChannelName}] Worker 异常退出", _channelName); }
        finally
        {
            await DisposeStrategyOnceAsync().ConfigureAwait(false);
            _shutdown.Dispose();
        }
    }

    private async Task DisposeStrategyOnceAsync()
    {
        if (Interlocked.Exchange(ref _strategyDisposed, 1) == 0)
            await _strategy.DisposeAsync().ConfigureAwait(false);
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
                if (latestPackage is not null && !ReferenceEquals(latestPackage, lastSentPackage))
                {
                    lastSendStartedAt = await SendPackageAsync(latestPackage).ConfigureAwait(false);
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
                lastSendStartedAt = await SendPackageAsync(latestPackage).ConfigureAwait(false);
                lastSentPackage = latestPackage;
                continue;
            }

            if (latestPackage is not null && _sendIntervalMs > 0)
            {
                var nextSendAt = lastSendStartedAt!.Value.AddMilliseconds(_sendIntervalMs);
                var delay = nextSendAt - _timeProvider.GetUtcNow();
                if (delay <= TimeSpan.Zero)
                {
                    lastSendStartedAt = await SendPackageAsync(latestPackage).ConfigureAwait(false);
                    lastSentPackage = latestPackage;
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
                            await SendPackageAsync(latestPackage).ConfigureAwait(false);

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
                    lastSendStartedAt = await SendPackageAsync(latestPackage).ConfigureAwait(false);
                    lastSentPackage = latestPackage;
                }

                continue;
            }

            pendingRead ??= _queue.Reader.WaitToReadAsync().AsTask();
            if (!await pendingRead.ConfigureAwait(false))
            {
                if (latestPackage is not null && !ReferenceEquals(latestPackage, lastSentPackage))
                    await SendPackageAsync(latestPackage).ConfigureAwait(false);

                return;
            }

            pendingRead = null;
        }
    }

    private async Task<DateTimeOffset> SendPackageAsync(SendPackage package)
    {
        await _sendConcurrencyLimiter.WaitAsync().ConfigureAwait(false);
        var sendStartedAt = _timeProvider.GetUtcNow();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(_sendTimeoutMs), _timeProvider);
            var result = await _strategy.SendAsync(package, timeout.Token).ConfigureAwait(false);
            if (!result.IsSuccess)
                _logger.LogWarning("通道 [{ChannelName}] 发送失败：{Error}", _channelName, result.ErrorMessage);
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning(ex, "通道 [{ChannelName}] 发送超时（{TimeoutMs}ms）", _channelName, _sendTimeoutMs);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "通道 [{ChannelName}] 发送异常 (ID={ChannelId})", _channelName, _channelId);
        }
        finally
        {
            _sendConcurrencyLimiter.Release();
        }

        return sendStartedAt;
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

                var now = _timeProvider.GetUtcNow();
                var message = await _reliableMessageStore.ClaimNextAsync(
                    _channelId,
                    now,
                    now.AddSeconds(Math.Clamp(leaseSeconds, 15, 600)),
                    Math.Clamp(_channel.MaxRetries, 0, 100),
                    _shutdown.Token);

                if (message is null)
                {
                    await timer.WaitForNextTickAsync(_shutdown.Token);
                    continue;
                }

                if (!string.Equals(message.ChannelVersion, _channelVersion, StringComparison.Ordinal))
                {
                    await _reliableMessageStore.MarkExpiredAsync(
                        message.MessageId,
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
                    _logger.LogError(exception, "可靠消息 {MessageId} 的负载无法解析，转入过期状态", message.MessageId);
                    await _reliableMessageStore.MarkExpiredAsync(message.MessageId, "Stored telemetry payload is invalid", _shutdown.Token);
                    continue;
                }

                if (samples is null)
                {
                    await _reliableMessageStore.MarkExpiredAsync(message.MessageId, "Stored telemetry payload is empty", _shutdown.Token);
                    continue;
                }

                var package = new SendPackage
                {
                    Channel = _channel,
                    MessageId = message.MessageId,
                    DataList = samples.Select(sample => sample.ToCollectedData()).ToList(),
                    Mappings = _channel.DataPointMappings
                };
                var attempt = await SendReliablePackageAsync(package);
                lastSendStartedAt = attempt.StartedAt;
                if (attempt.Result.IsSuccess)
                {
                    await _reliableMessageStore.MarkAcknowledgedAsync(
                        message.MessageId,
                        _timeProvider.GetUtcNow(),
                        _shutdown.Token);
                    continue;
                }

                var retryCount = message.RetryCount + 1;
                var maxRetries = Math.Clamp(_channel.MaxRetries, 0, 100);
                var retryAt = _timeProvider.GetUtcNow().Add(GetRetryDelay(retryCount));
                await _reliableMessageStore.ScheduleRetryAsync(
                    message.MessageId,
                    retryCount,
                    maxRetries,
                    retryAt,
                    SanitizeError(attempt.Result.ErrorMessage ?? "Delivery failed"),
                    _shutdown.Token);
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

    private async Task<(DateTimeOffset StartedAt, SendResult Result)> SendReliablePackageAsync(SendPackage package)
    {
        await _sendConcurrencyLimiter.WaitAsync();
        var startedAt = _timeProvider.GetUtcNow();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(_sendTimeoutMs), _timeProvider);
            var result = await _strategy.SendAsync(package, timeout.Token);
            if (!result.IsSuccess)
                _logger.LogWarning("可靠消息发送失败，通道 [{ChannelName}]：{Error}", _channelName, result.ErrorMessage);

            return (startedAt, result);
        }
        catch (OperationCanceledException exception)
        {
            _logger.LogWarning(exception, "可靠消息发送超时，通道 [{ChannelName}]", _channelName);
            return (startedAt, SendResult.Failure("Send timed out"));
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "可靠消息发送异常，通道 [{ChannelName}]", _channelName);
            return (startedAt, SendResult.Failure(exception.Message));
        }
        finally
        {
            _sendConcurrencyLimiter.Release();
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
