namespace EdgeGateway.Application.Common.Concurrency;

/// <summary>
/// Serializes asynchronous operations by key while removing idle lock entries.
/// </summary>
public sealed class AsyncKeyedLock<TKey> where TKey : notnull
{
    private readonly object _sync = new();
    private readonly Dictionary<TKey, Entry> _entries = new();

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

    private sealed class Entry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int ReferenceCount { get; set; }
    }

    private sealed class Releaser(AsyncKeyedLock<TKey> owner, TKey key, Entry entry) : IDisposable
    {
        private AsyncKeyedLock<TKey>? _owner = owner;

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(key, entry);
    }
}
