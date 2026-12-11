using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using EdgeGateway.Application.Collection.Models;

namespace EdgeGateway.Runtime.Collection.Processing;

/// <summary>Creates bounded, ordered raw-sample queues isolated by device runtime.</summary>
internal sealed class RawDataBus
{
    public const int DefaultCapacity = 256;

    public RawDataChannel CreateDeviceChannel(int deviceId, Func<RawSampleEnvelope, Task> consumer) =>
        new(deviceId, DefaultCapacity, consumer);
}

internal sealed record RawSampleEnvelope(
    int DeviceId,
    long SessionVersion,
    long ConfigurationVersion,
    CollectedData Data,
    CancellationToken CancellationToken);

internal sealed class RawDataChannel
{
    private readonly Channel<PendingRawSample> _channel;
    private readonly Func<RawSampleEnvelope, Task> _consumer;
    private readonly Task _worker;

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

    public async Task PublishAsync(
        CollectedData data,
        long sessionVersion,
        long configurationVersion,
        CancellationToken cancellationToken)
    {
        await PublishBatchAsync([data], sessionVersion, configurationVersion, cancellationToken);
    }

    public async Task PublishBatchAsync(
        IReadOnlyList<CollectedData> values,
        long sessionVersion,
        long configurationVersion,
        CancellationToken cancellationToken)
    {
        var completions = new List<Task>(values.Count);
        Exception? publishException = null;

        foreach (var value in values)
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                await _channel.Writer.WriteAsync(
                    new PendingRawSample(
                        new RawSampleEnvelope(DeviceId, sessionVersion, configurationVersion, value, cancellationToken),
                        completion),
                    cancellationToken);
                completions.Add(completion.Task);
            }
            catch (Exception exception)
            {
                publishException = exception;
                break;
            }
        }

        try
        {
            await Task.WhenAll(completions);
        }
        catch when (publishException is not null)
        {
            // Prefer the enqueue/cancellation error while observing any already-published items.
        }

        if (publishException is not null)
            ExceptionDispatchInfo.Capture(publishException).Throw();
    }

    public async Task CompleteAsync()
    {
        _channel.Writer.TryComplete();
        await _worker.ConfigureAwait(false);
    }

    private async Task ProcessQueueAsync()
    {
        await foreach (var pending in _channel.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                pending.Envelope.CancellationToken.ThrowIfCancellationRequested();
                await _consumer(pending.Envelope).ConfigureAwait(false);
                pending.Completion.TrySetResult();
            }
            catch (OperationCanceledException exception)
            {
                pending.Completion.TrySetCanceled(exception.CancellationToken);
            }
            catch (Exception exception)
            {
                pending.Completion.TrySetException(exception);
            }
        }
    }

    private sealed record PendingRawSample(RawSampleEnvelope Envelope, TaskCompletionSource Completion);
}
