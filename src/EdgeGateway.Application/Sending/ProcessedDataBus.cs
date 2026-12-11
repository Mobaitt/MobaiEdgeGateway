using System.Threading.Channels;
using EdgeGateway.Application.Collection.Models;

namespace EdgeGateway.Application.Sending;

/// <summary>Bounded handoff between collection aggregation and channel routing.</summary>
internal sealed class ProcessedDataBus
{
    public const int DefaultCapacity = 16;

    private readonly object _writerSync = new();
    private readonly Channel<ProcessedDataBatch> _channel;
    private long _sequence;
    private long _droppedSnapshots;
    private bool _isComplete;

    public ProcessedDataBus(int capacity = DefaultCapacity)
    {
        if (capacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacity));

        _channel = Channel.CreateBounded<ProcessedDataBatch>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
    }

    public long DroppedSnapshotCount => Interlocked.Read(ref _droppedSnapshots);

    public bool TryPublish(
        IReadOnlyList<CollectedData> values,
        CancellationToken cancellationToken,
        out long droppedSnapshotCount)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = new ProcessedDataBatch(
            Interlocked.Increment(ref _sequence),
            values.Select(CloneCollectedData).ToArray(),
            cancellationToken);

        lock (_writerSync)
        {
            if (_isComplete)
            {
                droppedSnapshotCount = DroppedSnapshotCount;
                return false;
            }

            if (_channel.Writer.TryWrite(snapshot))
            {
                droppedSnapshotCount = DroppedSnapshotCount;
                return true;
            }

            if (_channel.Reader.TryRead(out _))
                Interlocked.Increment(ref _droppedSnapshots);

            var published = _channel.Writer.TryWrite(snapshot);
            droppedSnapshotCount = DroppedSnapshotCount;
            return published;
        }
    }

    public IAsyncEnumerable<ProcessedDataBatch> ReadAllAsync(CancellationToken cancellationToken = default) =>
        _channel.Reader.ReadAllAsync(cancellationToken);

    public void Complete()
    {
        lock (_writerSync)
        {
            _isComplete = true;
            _channel.Writer.TryComplete();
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
}

internal sealed record ProcessedDataBatch(
    long Sequence,
    IReadOnlyList<CollectedData> Values,
    CancellationToken CancellationToken);
