// 业务说明：本运行时模块负责设备采集、数据处理与实时快照的调度和状态维护，协调异步任务并保证配置变更与设备生命周期一致。
using System.Collections.Concurrent;
using EdgeGateway.Application.Collection.Models;

namespace EdgeGateway.Runtime.Collection;

/// <summary>
/// 维护设备数据采集、处理和快照状态的读取、更新和清理，确保数据生命周期与设备运行状态一致。
/// Stores the last accepted sample for sending and the last observed sample for the UI.
/// The shared synchronization root also coordinates snapshot publication with configuration versions.
/// </summary>
internal sealed class SnapshotStore
{
    private readonly ConcurrentDictionary<int, TimestampedData> _sendable = new();
    private readonly ConcurrentDictionary<int, TimestampedData> _observed = new();
    private readonly ConcurrentDictionary<string, int> _tagIndex = new();
    private readonly Dictionary<int, SampleVersion> _versions = new();
    private readonly Dictionary<int, int> _versionOwners = new();

    public object SyncRoot { get; } = new();

    public bool IsEmpty
    {
        get { lock (SyncRoot) return _sendable.IsEmpty; }
    }

    public int Count
    {
        get { lock (SyncRoot) return _sendable.Count; }
    }

    /// <summary>
    /// 按点位编码读取最近一次发布的实时值。
    /// </summary>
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

    /// <summary>
    /// 筛选当前有效且允许发送的实时点位快照。
    /// </summary>
    public IReadOnlyList<TimestampedData> GetSendableSnapshots()
    {
        lock (SyncRoot)
            return _sendable.Values.ToArray();
    }

    /// <summary>
    /// 读取指定设备当前保存的全部实时点位快照。
    /// </summary>
    public IReadOnlyList<TimestampedData> GetDeviceSnapshots(int deviceId, bool includeRejected = false)
    {
        lock (SyncRoot)
        {
            var source = includeRejected ? _observed : _sendable;
            return source.Values.Where(snapshot => snapshot.Data.DeviceId == deviceId).ToArray();
        }
    }

    /// <summary>
    /// 写入点位最新快照并通知订阅该实时数据的消费者。
    /// </summary>
    public bool TryPublish(CollectedData data, DateTime lastUpdateTime, SampleVersion version)
    {
        lock (SyncRoot)
        {
            if (!TryAdvanceVersion(data.DataPointId, data.DeviceId, version))
                return false;

            if (data.Quality == DataQuality.Good && data.Value is not null)
                _tagIndex[data.Tag] = data.DataPointId;

            _sendable[data.DataPointId] = new TimestampedData
            {
                Data = data,
                LastUpdateTime = lastUpdateTime
            };
            _observed[data.DataPointId] = new TimestampedData
            {
                Data = data,
                LastUpdateTime = lastUpdateTime
            };
            return true;
        }
    }

    /// <summary>
    /// 发布实时点位快照并记录对应的观测信息。
    /// </summary>
    public bool TryPublishObserved(CollectedData data, DateTime lastUpdateTime, SampleVersion version)
    {
        lock (SyncRoot)
        {
            if (!TryAdvanceVersion(data.DataPointId, data.DeviceId, version))
                return false;

            _observed[data.DataPointId] = new TimestampedData
            {
                Data = data,
                LastUpdateTime = lastUpdateTime
            };
            return true;
        }
    }

    /// <summary>在点位仍接受该采样代际时，原子提交规则引擎的点位状态副作用。</summary>
    public bool TryApplyForNewerVersion(int dataPointId, SampleVersion version, Func<bool> isCurrent, Action sideEffect)
    {
        lock (SyncRoot)
        {
            if (!isCurrent() || (_versions.TryGetValue(dataPointId, out var latest) && version.CompareTo(latest) <= 0))
                return false;

            sideEffect();
            return true;
        }
    }

    /// <summary>
    /// 清除指定设备的实时快照，避免停用或删除后继续对外提供旧值。
    /// </summary>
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

            foreach (var id in _versionOwners.Where(pair => pair.Value == deviceId).Select(pair => pair.Key).ToArray())
            {
                _versions.Remove(id);
                _versionOwners.Remove(id);
            }

            RemoveUnmappedTags();
            return sendableIds.Length;
        }
    }

    /// <summary>网关完成最终发送后清除所有设备快照，避免关闭期间遗留过期数据。</summary>
    public int ClearAll()
    {
        lock (SyncRoot)
        {
            var count = _sendable.Count;
            _sendable.Clear();
            _observed.Clear();
            _tagIndex.Clear();
            _versions.Clear();
            _versionOwners.Clear();
            return count;
        }
    }

    /// <summary>
    /// 从实时快照中移除指定点位，响应点位删除或解绑操作。
    /// </summary>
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

    private bool TryAdvanceVersion(int dataPointId, int deviceId, SampleVersion version)
    {
        if (_versions.TryGetValue(dataPointId, out var latest) && version.CompareTo(latest) <= 0)
            return false;

        _versions[dataPointId] = version;
        _versionOwners[dataPointId] = deviceId;
        return true;
    }
}

/// <summary>为每个采样事件记录设备会话、点位配置和入队顺序，防止迟到结果覆盖较新的业务状态。</summary>
internal readonly record struct SampleVersion(long SessionVersion, long ConfigurationVersion, long Sequence)
    : IComparable<SampleVersion>
{
    public int CompareTo(SampleVersion other)
    {
        var session = SessionVersion.CompareTo(other.SessionVersion);
        if (session != 0) return session;
        var configuration = ConfigurationVersion.CompareTo(other.ConfigurationVersion);
        return configuration != 0 ? configuration : Sequence.CompareTo(other.Sequence);
    }
}
