using EdgeGateway.Domain.Connections;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Modbus;

namespace EdgeGateway.Infrastructure.Communication.Modbus;

/// <summary>Owns physical Modbus sessions and hands logical devices reference-counted leases.</summary>
public sealed class ModbusConnectionRuntime
{
    private readonly object _sync = new();
    private readonly Dictionary<string, RuntimeEntry> _entries = new(StringComparer.Ordinal);

    internal async Task<Lease> AcquireAsync(Device device)
    {
        var connection = Snapshot(device.Connection ?? FromLegacyDevice(device, device.Id));
        var key = BuildRuntimeKey(connection, device.Id);

        while (true)
        {
            Task? closingTask = null;
            lock (_sync)
            {
                if (_entries.TryGetValue(key, out var existing))
                {
                    if (existing.IsClosing)
                        closingTask = existing.Closed.Task;
                    else
                    {
                        if (!SamePhysicalConfiguration(existing.Connection, connection))
                        {
                            var resource = connection.ModbusMode == ModbusConnectionMode.Rtu
                                ? $"RTU 串口 {connection.Address}"
                                : $"TCP connection ID={connection.Id}";
                            throw new InvalidOperationException(
                                $"{resource} 已由连接“{existing.Connection.Name}”以不同参数占用；请检查连接配置。");
                        }

                        existing.ReferenceCount++;
                        return new Lease(this, existing);
                    }
                }
                else
                {
                    var entry = new RuntimeEntry(key, connection);
                    _entries.Add(key, entry);
                    return new Lease(this, entry);
                }
            }

            if (closingTask is not null)
                await closingTask.ConfigureAwait(false);
        }
    }

    private async ValueTask ReleaseAsync(RuntimeEntry entry)
    {
        lock (_sync)
        {
            if (entry.ReferenceCount <= 0)
                return;

            entry.ReferenceCount--;
            if (entry.ReferenceCount > 0)
                return;

            entry.IsClosing = true;
        }

        try
        {
            await entry.Scheduler.ExecuteAsync(() =>
            {
                entry.Session.Disconnect();
                return Task.FromResult(true);
            }, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
            {
                if (_entries.TryGetValue(entry.Key, out var current) && ReferenceEquals(current, entry))
                    _entries.Remove(entry.Key);
                entry.Closed.TrySetResult();
            }
        }
    }

    private static string BuildRuntimeKey(Connection connection, int deviceId) =>
        connection.ModbusMode == ModbusConnectionMode.Rtu
            ? $"RTU|{ConnectionAddressNormalizer.NormalizeSerialAddress(connection.Address)}"
            : $"TCP|{(connection.Id > 0 ? $"connection:{connection.Id}" : $"device:{deviceId}")}";

    private static bool SamePhysicalConfiguration(Connection left, Connection right) =>
        left.ModbusMode == right.ModbusMode &&
        (left.ModbusMode == ModbusConnectionMode.Rtu
            ? string.Equals(
                  ConnectionAddressNormalizer.NormalizeSerialAddress(left.Address),
                  ConnectionAddressNormalizer.NormalizeSerialAddress(right.Address),
                  StringComparison.Ordinal) &&
              left.ModbusBaudRate == right.ModbusBaudRate &&
              left.ModbusDataBits == right.ModbusDataBits &&
              left.ModbusParity == right.ModbusParity &&
              left.ModbusStopBits == right.ModbusStopBits
            : string.Equals(left.Address.Trim(), right.Address.Trim(), StringComparison.OrdinalIgnoreCase) && left.Port == right.Port);

    private static Connection FromLegacyDevice(Device device, int deviceId) => new()
    {
        Id = device.ConnectionId ?? 0,
        Name = device.Name,
        Protocol = device.Protocol,
        DriverId = device.DriverId,
        ModbusMode = device.ModbusMode,
        Address = device.Address,
        Port = device.Port,
        ModbusBaudRate = device.ModbusBaudRate,
        ModbusDataBits = device.ModbusDataBits,
        ModbusParity = device.ModbusParity,
        ModbusStopBits = device.ModbusStopBits,
        ConfigurationVersion = Math.Max(deviceId, 1)
    };

    private static Connection Snapshot(Connection connection) => new()
    {
        Id = connection.Id,
        Name = connection.Name,
        Protocol = connection.Protocol,
        DriverId = connection.DriverId,
        IsEnabled = connection.IsEnabled,
        TimeoutMs = connection.TimeoutMs,
        ConfigurationVersion = connection.ConfigurationVersion,
        ModbusMode = connection.ModbusMode,
        Address = connection.Address.Trim(),
        Port = connection.Port,
        ModbusBaudRate = connection.ModbusBaudRate,
        ModbusDataBits = connection.ModbusDataBits,
        ModbusParity = connection.ModbusParity,
        ModbusStopBits = connection.ModbusStopBits
    };

    internal sealed class Lease : IAsyncDisposable
    {
        private readonly ModbusConnectionRuntime _owner;
        private readonly RuntimeEntry _entry;
        private int _released;

        internal Lease(ModbusConnectionRuntime owner, RuntimeEntry entry)
        {
            _owner = owner;
            _entry = entry;
        }

        internal bool IsConnected => _entry.Session.IsConnected;
        internal Connection Connection => _entry.Connection;

        internal bool Matches(Connection connection, int deviceId) =>
            string.Equals(_entry.Key, BuildRuntimeKey(connection, deviceId), StringComparison.Ordinal) &&
            SamePhysicalConfiguration(_entry.Connection, connection);

        internal Task EnsureConnectedAsync(int timeoutMs, CancellationToken cancellationToken) =>
            ExecuteAsync(async session =>
            {
                if (_entry.IsClosing)
                    throw new IOException("Modbus connection lease has been released.");
                if (_entry.Session.Matches(_entry.Connection))
                    return true;

                try
                {
                    await _entry.Session.ConnectAsync(_entry.Connection, timeoutMs, cancellationToken).ConfigureAwait(false);
                    return true;
                }
                catch
                {
                    _entry.Session.Disconnect();
                    throw;
                }
            }, cancellationToken);

        internal Task<T> ExecuteAsync<T>(Func<ModbusSession, Task<T>> operation, CancellationToken cancellationToken) =>
            _entry.Scheduler.ExecuteAsync(async () =>
            {
                if (Volatile.Read(ref _released) != 0 || _entry.IsClosing)
                    throw new IOException("Modbus connection lease has been released.");
                return await operation(_entry.Session).ConfigureAwait(false);
            }, cancellationToken);

        internal Task ExecuteAsync(Action<ModbusSession> operation, CancellationToken cancellationToken) =>
            ExecuteAsync(session =>
            {
                operation(session);
                return Task.FromResult(true);
            }, cancellationToken);

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
                return;
            await _owner.ReleaseAsync(_entry).ConfigureAwait(false);
        }
    }

    internal sealed class RuntimeEntry(string key, Connection connection)
    {
        public string Key { get; } = key;
        public Connection Connection { get; } = connection;
        public ModbusSession Session { get; } = new();
        public ConnectionRequestScheduler Scheduler { get; } = new();
        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ReferenceCount { get; set; } = 1;
        public bool IsClosing { get; set; }
    }
}

/// <summary>FIFO scheduler serializing requests that share one Modbus physical session.</summary>
internal sealed class ConnectionRequestScheduler
{
    private readonly object _sync = new();
    private Task _tail = Task.CompletedTask;

    public async Task<T> ExecuteAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        var turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task previous;
        lock (_sync)
        {
            previous = _tail;
            _tail = turn.Task;
        }

        try
        {
            await previous.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Keep the queue ordered even if a waiting caller is canceled.
            await previous.ConfigureAwait(false);
            turn.TrySetResult();
            throw;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await operation().ConfigureAwait(false);
        }
        finally
        {
            turn.TrySetResult();
        }
    }
}
