// 业务说明：按设备或通道等业务键串行化互斥操作，同时允许不同对象并行处理，避免配置热更新和运行任务相互覆盖。
namespace EdgeGateway.Application.Common.Concurrency;

/// <summary>
/// 负责网关设备接入和运行管理相关能力，并保持网关内部接口和领域语义一致。
/// Serializes asynchronous operations by key while removing idle lock entries.
/// </summary>
public sealed class AsyncKeyedLock<TKey> where TKey : notnull
{
    private readonly object _sync = new();
    private readonly Dictionary<TKey, Entry> _entries = new();

    /// <summary>
    /// 获取指定业务键的异步互斥锁，避免同一资源被并发修改。
    /// </summary>
    public async ValueTask<IDisposable> LockAsync(TKey key, CancellationToken cancellationToken = default)
    {
        Entry entry;
        lock (_sync)
        {
            if (!_entries.TryGetValue(key, out entry!))
            {
                entry = new Entry();
                _entries.Add(key, entry);
            }

            entry.ReferenceCount++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new Releaser(this, key, entry);
        }
        catch
        {
            ReleaseReference(key, entry, releaseSemaphore: false);
            throw;
        }
    }

    private void Release(TKey key, Entry entry) => ReleaseReference(key, entry, releaseSemaphore: true);

    private void ReleaseReference(TKey key, Entry entry, bool releaseSemaphore)
    {
        if (releaseSemaphore)
            entry.Semaphore.Release();

        lock (_sync)
        {
            entry.ReferenceCount--;
            if (entry.ReferenceCount == 0 && _entries.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
            {
                _entries.Remove(key);
                entry.Semaphore.Dispose();
            }
        }
    }
/// <summary>
/// 保存某个并发键对应的异步互斥量及其引用计数，支持安全回收锁对象。
/// </summary>

    private sealed class Entry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int ReferenceCount { get; set; }
    }
/// <summary>
/// 在异步临界区结束时释放对应键的互斥量并更新引用计数。
/// </summary>

    private sealed class Releaser(AsyncKeyedLock<TKey> owner, TKey key, Entry entry) : IDisposable
    {
        private AsyncKeyedLock<TKey>? _owner = owner;

        /// <summary>
        /// 退出资源临界区并释放对应业务键的异步互斥锁。
        /// </summary>
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(key, entry);
    }
}
