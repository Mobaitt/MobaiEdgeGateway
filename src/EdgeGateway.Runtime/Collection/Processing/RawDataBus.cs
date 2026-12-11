// 业务说明：本运行时模块负责设备采集、数据处理与实时快照的调度和状态维护，协调异步任务并保证配置变更与设备生命周期一致。
using System.Runtime.ExceptionServices;
using System.Collections.Concurrent;
using System.Threading.Channels;
using EdgeGateway.Runtime.Collection;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Diagnostics;

namespace EdgeGateway.Runtime.Collection.Processing;

/// <summary>为每个设备运行实例提供有界且有序的原始采样入口，避免慢规则处理阻塞其他设备采集。</summary>
internal sealed class RawDataBus
{
    public const int DefaultCapacity = 256;

    /// <summary>
    /// 为设备创建隔离的原始采集样本通道。
    /// </summary>
    public RawDataChannel CreateDeviceChannel(int deviceId, Func<RawSampleEnvelope, Task> consumer) =>
        new(deviceId, DefaultCapacity, consumer);
}
/// <summary>
/// 为原始采集样本附加设备标识与采集上下文，便于后续处理和路由。
/// </summary>

internal sealed record RawSampleEnvelope(
    int DeviceId,
    SampleVersion Version,
    CollectedData Data,
    CancellationToken CancellationToken);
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
    private readonly ConcurrentQueue<Exception> _processingErrors = new();
    private readonly object _completionSync = new();
    private Task? _completionTask;
    private long _nextLocalSequence;
    private long _acceptedCount;
    private long _processedCount;

    public RawDataChannel(int deviceId, int capacity, Func<RawSampleEnvelope, Task> consumer)
    {
        DeviceId = deviceId;
        _consumer = consumer;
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
                _processingCancellation.Token)).ToArray();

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
                _processingCancellation.Token)).ToArray();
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
        if (!_processingErrors.IsEmpty)
            throw new AggregateException($"设备 {DeviceId} 原始采样处理中有失败项。", _processingErrors);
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
            }
            catch (OperationCanceledException exception)
            {
                pending.Completion?.TrySetCanceled(exception.CancellationToken);
            }
            catch (Exception exception)
            {
                if (pending.Completion is not null)
                    pending.Completion.TrySetException(exception);
                else
                    _processingErrors.Enqueue(exception);
            }
        }
    }
/// <summary>
/// 标记尚未被数据处理流水线消费的原始样本及其排队状态。
/// </summary>

    private sealed record PendingRawSample(RawSampleEnvelope Envelope, TaskCompletionSource? Completion);
}

/// <summary>设备原始样本处理队列在限定等待时间内未能接受本批数据。</summary>
internal sealed class RawDataAdmissionTimeoutException(int deviceId, int acceptedCount, int requestedCount, TimeSpan timeout)
    : TimeoutException($"设备 {deviceId} 原始数据队列在 {timeout.TotalMilliseconds:F0}ms 内仅接受 {acceptedCount}/{requestedCount} 条样本。")
{
    public int DeviceId { get; } = deviceId;
    public int AcceptedCount { get; } = acceptedCount;
    public int RequestedCount { get; } = requestedCount;
}
