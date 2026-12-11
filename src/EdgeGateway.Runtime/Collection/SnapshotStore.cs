using System.Collections.Concurrent;
using EdgeGateway.Application.Collection.Models;

namespace EdgeGateway.Runtime.Collection;

/// <summary>
/// Stores the last accepted sample for sending and the last observed sample for the UI.
/// The shared synchronization root also coordinates snapshot publication with configuration versions.
/// </summary>
internal sealed class SnapshotStore
{
    private readonly ConcurrentDictionary<int, TimestampedData> _sendable = new();
    private readonly ConcurrentDictionary<int, TimestampedData> _observed = new();
    private readonly ConcurrentDictionary<string, int> _tagIndex = new();

    public object SyncRoot { get; } = new();

    public bool IsEmpty
    {
        get { lock (SyncRoot) return _sendable.IsEmpty; }
    }

    public int Count
    {
        get { lock (SyncRoot) return _sendable.Count; }
    }

    public object? GetValueByTag(string tag, TimeSpan expiration, DateTime now)
    {
        lock (SyncRoot)
        {
            if (!_tagIndex.TryGetValue(tag, out var dataPointId) ||
                !_sendable.TryGetValue(dataPointId, out var snapshot) ||
                snapshot.IsExpired(expiration, now))
            {
                return null;
            }

            return snapshot.Data.Value;
        }
    }

    public IReadOnlyList<TimestampedData> GetSendableSnapshots()
    {
        lock (SyncRoot)
            return _sendable.Values.ToArray();
    }

    public IReadOnlyList<TimestampedData> GetDeviceSnapshots(int deviceId, bool includeRejected = false)
    {
        lock (SyncRoot)
        {
            var source = includeRejected ? _observed : _sendable;
            return source.Values.Where(snapshot => snapshot.Data.DeviceId == deviceId).ToArray();
        }
    }

    public void Publish(CollectedData data, DateTime lastUpdateTime)
    {
        lock (SyncRoot)
        {
            if (data.Quality == DataQuality.Good && data.Value is not null)
                _tagIndex[data.Tag] = data.DataPointId;

            _sendable[data.DataPointId] = new TimestampedData
            {
                Data = data,
                LastUpdateTime = lastUpdateTime
            };
        }
    }

    public void PublishObserved(CollectedData data, DateTime lastUpdateTime)
    {
        lock (SyncRoot)
        {
            _observed[data.DataPointId] = new TimestampedData
            {
                Data = data,
                LastUpdateTime = lastUpdateTime
            };
        }
    }

    public int ClearDevice(int deviceId)
    {
        lock (SyncRoot)
        {
            var sendableIds = _sendable
                .Where(pair => pair.Value.Data.DeviceId == deviceId)
                .Select(pair => pair.Key)
                .ToArray();
            foreach (var id in sendableIds)
                _sendable.TryRemove(id, out _);

            var observedIds = _observed
                .Where(pair => pair.Value.Data.DeviceId == deviceId)
                .Select(pair => pair.Key)
                .ToArray();
            foreach (var id in observedIds)
                _observed.TryRemove(id, out _);

            RemoveUnmappedTags();
            return sendableIds.Length;
        }
    }

    public void RemoveDataPoint(int dataPointId)
    {
        lock (SyncRoot)
        {
            _sendable.TryRemove(dataPointId, out _);
            _observed.TryRemove(dataPointId, out _);
            foreach (var tag in _tagIndex
                         .Where(pair => pair.Value == dataPointId)
                         .Select(pair => pair.Key)
                         .ToArray())
            {
                _tagIndex.TryRemove(tag, out _);
            }
        }
    }

    private void RemoveUnmappedTags()
    {
        foreach (var tag in _tagIndex
                     .Where(pair => !_sendable.ContainsKey(pair.Value))
                     .Select(pair => pair.Key)
                     .ToArray())
        {
            _tagIndex.TryRemove(tag, out _);
        }
    }
}
