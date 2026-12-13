// 业务说明：本运行时模块负责设备采集、数据处理与实时快照的调度和状态维护，协调异步任务并保证配置变更与设备生命周期一致。
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using EdgeGateway.Runtime.Collection;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Diagnostics;

namespace EdgeGateway.Runtime.Collection.Processing;

/// <summary>为每个设备运行实例提供有界且有序的原始采样入口，避免慢规则处理阻塞其他设备采集。</summary>
internal sealed class RawDataBus
{
    public const int DefaultCapacity = 256;
    public const int DefaultRecentFailureCapacity = 100;
    public const int DefaultFailureMessageLimit = 512;

    private readonly int _recentFailureCapacity;
    private readonly int _failureMessageLimit;

    public RawDataBus(
        int recentFailureCapacity = DefaultRecentFailureCapacity,
        int failureMessageLimit = DefaultFailureMessageLimit)
    {
        _recentFailureCapacity = Math.Clamp(recentFailureCapacity, 1, 10000);
        _failureMessageLimit = Math.Clamp(failureMessageLimit, 32, 4096);
    }

    /// <summary>
    /// 为设备创建隔离的原始采集样本通道。
    /// </summary>
    public RawDataChannel CreateDeviceChannel(int deviceId, Func<RawSampleEnvelope, Task> consumer) =>
        new(deviceId, DefaultCapacity, consumer, _recentFailureCapacity, _failureMessageLimit);
}
/// <summary>
/// 为原始采集样本附加设备标识与采集上下文，便于后续处理和路由。
/// </summary>

internal sealed record RawSampleEnvelope(
    int DeviceId,
    SampleVersion Version,
    CollectedData Data,
    CancellationToken CancellationToken,
    Action<Exception> FailureReporter)
{
    private int _failed;

    public bool HasProcessingFailure => Volatile.Read(ref _failed) != 0;

    public void ReportProcessingFailure(Exception exception)
    {
        if (Interlocked.Exchange(ref _failed, 1) == 0)
            FailureReporter(exception);
    }
}
/// <summary>
/// 按设备隔离原始样本队列，缓冲采集结果并交给数据处理流水线。
/// </summary>

internal sealed class RawDataChannel
{
    private readonly Channel<PendingRawSample> _channel;
    private readonly Func<RawSampleEnvelope, Task> _consumer;
    private readonly CancellationTokenSource _processingCancellation = new();
    private readonly Task _worker;
    private readonly SemaphoreSlim _writerLock = new(1, 1);
    private readonly object _failureSync = new();
    private readonly ProcessingFailureSummary?[] _recentFailures;
    private readonly int _failureMessageLimit;
    private readonly object _completionSync = new();
    private Task? _completionTask;
    private long _nextLocalSequence;
    private long _acceptedCount;
    private long _processedCount;
    private long _totalFailureCount;
    private long _consecutiveFailureCount;
    private long _drainFailureCount;
    private int _nextFailureIndex;
    private int _recentFailureCount;
    private int _completionStarted;

    public RawDataChannel(int deviceId, int capacity, Func<RawSampleEnvelope, Task> consumer, int recentFailureCapacity, int failureMessageLimit)
    {
        DeviceId = deviceId;
        _consumer = consumer;
        _recentFailures = new ProcessingFailureSummary[Math.Clamp(recentFailureCapacity, 1, 10000)];
        _failureMessageLimit = Math.Clamp(failureMessageLimit, 32, 4096);
        _channel = Channel.CreateBounded<PendingRawSample>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
        _worker = Task.Run(ProcessQueueAsync);
    }

    public int DeviceId { get; }
    public long AcceptedCount => Interlocked.Read(ref _acceptedCount);
    public long ProcessedCount => Interlocked.Read(ref _processedCount);
    public long TotalFailureCount => Interlocked.Read(ref _totalFailureCount);
    public long ConsecutiveFailureCount => Interlocked.Read(ref _consecutiveFailureCount);
    public ProcessingFailureSummary? LastFailure
    {
        get
        {
            lock (_failureSync)
                return _recentFailureCount == 0 ? null : _recentFailures[(_nextFailureIndex - 1 + _recentFailures.Length) % _recentFailures.Length];
        }
    }

    public IReadOnlyList<ProcessingFailureSummary> GetRecentFailures()
    {
        lock (_failureSync)
        {
            var result = new ProcessingFailureSummary[_recentFailureCount];
            var first = (_nextFailureIndex - _recentFailureCount + _recentFailures.Length) % _recentFailures.Length;
            for (var index = 0; index < result.Length; index++)
                result[index] = _recentFailures[(first + index) % _recentFailures.Length]!;
            return result;
        }
    }

    /// <summary>
    /// 将单条原始采集样本排入设备处理通道。
    /// </summary>
    public async Task PublishAsync(
        CollectedData data,
        long sessionVersion,
        long configurationVersion,
        CancellationToken cancellationToken,
        Func<long>? nextSequence = null)
    {
        await PublishBatchAsync([data], sessionVersion, configurationVersion, cancellationToken, nextSequence);
    }

    /// <summary>
    /// 将一批原始采集样本按顺序排入设备处理通道。
    /// </summary>
    public async Task PublishBatchAsync(
        IReadOnlyList<CollectedData> values,
        long sessionVersion,
        long configurationVersion,
        CancellationToken cancellationToken,
        Func<long>? nextSequence = null)
    {
        await _writerLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        var completions = new List<Task>(values.Count);
        Exception? publishException = null;
        try
        {
            var sequenceFactory = nextSequence ?? (() => Interlocked.Increment(ref _nextLocalSequence));
            var envelopes = values.Select(value => new RawSampleEnvelope(
                DeviceId,
                new SampleVersion(sessionVersion, configurationVersion, sequenceFactory()),
                value,
                _processingCancellation.Token,
                RecordProcessingFailure)).ToArray();

            foreach (var envelope in envelopes)
            {
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                GatewayInstrumentation.RecordRawQueueDepthAdded();
                try
                {
                    await _channel.Writer.WriteAsync(new PendingRawSample(envelope, completion), cancellationToken);
                    Interlocked.Increment(ref _acceptedCount);
                    GatewayInstrumentation.RecordRawSampleAccepted();
                    completions.Add(completion.Task);
                }
                catch (Exception exception)
                {
                    GatewayInstrumentation.RecordRawSampleDequeued();
                    publishException = exception;
                    break;
                }
            }
        }
        finally
        {
            _writerLock.Release();
        }

        try { await Task.WhenAll(completions).ConfigureAwait(false); }
        catch when (publishException is not null)
        {
            // Prefer the enqueue/cancellation error while observing any already-published items.
        }

        if (publishException is not null)
            ExceptionDispatchInfo.Capture(publishException).Throw();
    }

    /// <summary>只等待有限时间将样本交给设备处理队列，不等待规则执行完成。</summary>
    public async Task<int> EnqueueBatchAsync(
        IReadOnlyList<CollectedData> values,
        long sessionVersion,
        long configurationVersion,
        CancellationToken admissionToken,
        TimeSpan admissionTimeout,
        Func<long>? nextSequence = null)
    {
        var accepted = 0;
        using var timeout = new CancellationTokenSource(admissionTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(admissionToken, timeout.Token);
        await _writerLock.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            var sequenceFactory = nextSequence ?? (() => Interlocked.Increment(ref _nextLocalSequence));
            var envelopes = values.Select(value => new RawSampleEnvelope(
                DeviceId,
                new SampleVersion(sessionVersion, configurationVersion, sequenceFactory()),
                value,
                _processingCancellation.Token,
                RecordProcessingFailure)).ToArray();
            foreach (var envelope in envelopes)
            {
                GatewayInstrumentation.RecordRawQueueDepthAdded();
                try
                {
                    await _channel.Writer.WriteAsync(
                        new PendingRawSample(envelope, null),
                        linked.Token);
                }
                catch
                {
                    GatewayInstrumentation.RecordRawSampleDequeued();
                    throw;
                }
                accepted++;
                Interlocked.Increment(ref _acceptedCount);
                GatewayInstrumentation.RecordRawSampleAccepted();
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !admissionToken.IsCancellationRequested)
        {
            GatewayInstrumentation.RecordRawIngressRejected(values.Count - accepted);
            throw new RawDataAdmissionTimeoutException(DeviceId, accepted, values.Count, admissionTimeout);
        }
        finally
        {
            _writerLock.Release();
        }

        return accepted;
    }

    /// <summary>
    /// 结束设备原始样本通道并让消费者完成剩余处理。
    /// </summary>
    public Task CompleteAsync(bool cancelPendingProcessing = false)
    {
        lock (_completionSync)
            return _completionTask ??= CompleteCoreAsync(cancelPendingProcessing);
    }

    private async Task CompleteCoreAsync(bool cancelPendingProcessing)
    {
        Interlocked.Exchange(ref _completionStarted, 1);
        await _writerLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (cancelPendingProcessing)
                await _processingCancellation.CancelAsync().ConfigureAwait(false);
            _channel.Writer.TryComplete();
        }
        finally
        {
            _writerLock.Release();
        }
        await _worker.ConfigureAwait(false);
        _processingCancellation.Dispose();
        var drainFailures = Interlocked.Read(ref _drainFailureCount);
        if (drainFailures > 0)
            throw new RawDataProcessingException(DeviceId, drainFailures, GetRecentFailures());
    }

    private async Task ProcessQueueAsync()
    {
        await foreach (var pending in _channel.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            GatewayInstrumentation.RecordRawSampleDequeued();
            try
            {
                pending.Envelope.CancellationToken.ThrowIfCancellationRequested();
                await _consumer(pending.Envelope).ConfigureAwait(false);
                pending.Completion?.TrySetResult();
                Interlocked.Increment(ref _processedCount);
                if (!pending.Envelope.HasProcessingFailure)
                    Interlocked.Exchange(ref _consecutiveFailureCount, 0);
            }
            catch (OperationCanceledException exception)
            {
                pending.Completion?.TrySetCanceled(exception.CancellationToken);
            }
            catch (Exception exception)
            {
                pending.Envelope.ReportProcessingFailure(exception);
                if (pending.Completion is not null)
                    pending.Completion.TrySetException(exception);
            }
        }
    }

    /// <summary>只保存脱敏、有界的异常摘要，完整异常由调用层结构化日志记录。</summary>
    private void RecordProcessingFailure(Exception exception)
    {
        var message = SanitizeFailureMessage(exception.Message);
        var summary = new ProcessingFailureSummary(DateTimeOffset.UtcNow, exception.GetType().Name, message);
        Interlocked.Increment(ref _totalFailureCount);
        Interlocked.Increment(ref _consecutiveFailureCount);
        if (Volatile.Read(ref _completionStarted) != 0)
            Interlocked.Increment(ref _drainFailureCount);

        lock (_failureSync)
        {
            _recentFailures[_nextFailureIndex] = summary;
            _nextFailureIndex = (_nextFailureIndex + 1) % _recentFailures.Length;
            _recentFailureCount = Math.Min(_recentFailureCount + 1, _recentFailures.Length);
        }
    }

    private string SanitizeFailureMessage(string message)
    {
        var sanitized = System.Text.RegularExpressions.Regex.Replace(
            message,
            "(?i)(password|token|authorization|secret)(\\s*[:=]\\s*)(?:bearer\\s+)?[^&\\s,;]+",
            "$1$2[redacted]");
        return sanitized.Length <= _failureMessageLimit ? sanitized : sanitized[.._failureMessageLimit];
    }
/// <summary>
/// 标记尚未被数据处理流水线消费的原始样本及其排队状态。
/// </summary>

    private sealed record PendingRawSample(RawSampleEnvelope Envelope, TaskCompletionSource? Completion);
}

/// <summary>仅汇总本次停机排空期间的处理失败，并携带固定容量的最近错误摘要。</summary>
internal sealed class RawDataProcessingException(
    int deviceId,
    long drainFailureCount,
    IReadOnlyList<ProcessingFailureSummary> recentFailures)
    : InvalidOperationException($"设备 {deviceId} 停机排空期间有 {drainFailureCount} 条原始样本处理失败。")
{
    public int DeviceId { get; } = deviceId;
    public long DrainFailureCount { get; } = drainFailureCount;
    public IReadOnlyList<ProcessingFailureSummary> RecentFailures { get; } = recentFailures;
}

/// <summary>设备原始样本处理队列在限定等待时间内未能接受本批数据。</summary>
internal sealed class RawDataAdmissionTimeoutException(int deviceId, int acceptedCount, int requestedCount, TimeSpan timeout)
    : TimeoutException($"设备 {deviceId} 原始数据队列在 {timeout.TotalMilliseconds:F0}ms 内仅接受 {acceptedCount}/{requestedCount} 条样本。")
{
    public int DeviceId { get; } = deviceId;
    public int AcceptedCount { get; } = acceptedCount;
    public int RequestedCount { get; } = requestedCount;
}
