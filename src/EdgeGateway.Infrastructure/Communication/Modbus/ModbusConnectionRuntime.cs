// 业务说明：本通信适配模块负责Modbus 点位地址、寄存器读写与设备连接的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using EdgeGateway.Domain.Connections;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Modbus;
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Diagnostics;
using System.Diagnostics;

namespace EdgeGateway.Infrastructure.Communication.Modbus;

/// <summary>管理共享的 Modbus TCP/RTU 物理会话，为逻辑设备发放引用计数租约，避免同一串口被重复打开。</summary>
public sealed class ModbusConnectionRuntime
{
    private readonly object _sync = new();
    private readonly Dictionary<string, RuntimeEntry> _entries = new(StringComparer.Ordinal);
    private readonly TimeSpan _physicalCloseTimeout;

    public ModbusConnectionRuntime(TimeSpan? physicalCloseTimeout = null)
    {
        _physicalCloseTimeout = physicalCloseTimeout ?? TimeSpan.FromSeconds(5);
    }

    internal async Task<Lease> AcquireAsync(Device device, CancellationToken cancellationToken)
    {
        var connection = Snapshot(device.Connection ?? FromLegacyDevice(device, device.Id));
        var key = BuildRuntimeKey(connection, device.Id);
        long? waitStartedAt = null;

        try
        {
            while (true)
            {
                Task? closingTask = null;
                Task? closeFaultTask = null;
                lock (_sync)
                {
                    if (_entries.TryGetValue(key, out var existing))
                    {
                        if (existing.IsFaulted)
                            throw new IOException($"Modbus 物理连接 {connection.Address} 关闭失败，已隔离以防同一串口重复打开。");
                        if (existing.IsClosing)
                        {
                            closingTask = existing.Closed.Task;
                            closeFaultTask = existing.CloseFaulted.Task;
                        }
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
                {
                    waitStartedAt ??= Stopwatch.GetTimestamp();
                    await Task.WhenAny(closingTask, closeFaultTask!).WaitAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            if (waitStartedAt.HasValue)
                GatewayInstrumentation.RecordConnectionWait(Stopwatch.GetElapsedTime(waitStartedAt.Value));
        }
    }

    private async ValueTask<PhysicalConnectionState> ReleaseAsync(RuntimeEntry entry)
    {
        lock (_sync)
        {
            if (entry.ReferenceCount <= 0)
                return GetPhysicalConnectionStateLocked(entry);

            entry.ReferenceCount--;
            if (entry.ReferenceCount > 0)
                return PhysicalConnectionState.SharedInUse;

            entry.IsClosing = true;
        }

        var closeTask = entry.Scheduler.ExecuteAsync(() =>
        {
            entry.Session.Disconnect();
            return Task.FromResult(true);
        }, CancellationToken.None);

        try
        {
            // 关闭占用物理总线的最终任务不接收调用者令牌，但调用者等待最长五秒。
            await closeTask.WaitAsync(_physicalCloseTimeout).ConfigureAwait(false);
            CompletePhysicalClose(entry);
            return PhysicalConnectionState.Closed;
        }
        catch (TimeoutException)
        {
            MarkPhysicalCloseFaulted(entry);
            ScheduleLateCloseCompletion(entry, closeTask);
            throw;
        }
        catch
        {
            // 关闭失败时保留隔离记录，禁止同一串口被新会话抢占。
            MarkPhysicalCloseFaulted(entry);
            throw;
        }
    }

    private async Task CompleteCloseAfterPhysicalOperationAsync(RuntimeEntry entry, Task operation)
    {
        try
        {
            await operation.ConfigureAwait(false);
            CompletePhysicalClose(entry);
        }
        catch
        {
            MarkPhysicalCloseFaulted(entry);
        }
    }

    private void ScheduleLateCloseCompletion(RuntimeEntry entry, Task operation)
    {
        lock (_sync)
        {
            if (entry.LateCloseCompletion is not null)
                return;

            // 后台收尾任务只负责观察迟到的物理关闭；任务引用保存在隔离条目上，避免无主清理。
            entry.LateCloseCompletion = Task.Run(() => CompleteCloseAfterPhysicalOperationAsync(entry, operation));
        }
    }

    private void CompletePhysicalClose(RuntimeEntry entry)
    {
        lock (_sync)
        {
            if (_entries.TryGetValue(entry.Key, out var current) && ReferenceEquals(current, entry))
                _entries.Remove(entry.Key);
            entry.IsClosed = true;
            entry.IsClosing = false;
            entry.IsFaulted = false;
            entry.Closed.TrySetResult();
        }
    }

    private void MarkPhysicalCloseFaulted(RuntimeEntry entry)
    {
        var newlyFaulted = false;
        lock (_sync)
        {
            newlyFaulted = !entry.IsFaulted;
            entry.IsFaulted = true;
            entry.CloseFaulted.TrySetResult();
        }
        if (newlyFaulted)
            GatewayInstrumentation.RecordConnectionCloseFault();
    }

    private PhysicalConnectionState GetPhysicalConnectionState(RuntimeEntry entry)
    {
        lock (_sync)
            return GetPhysicalConnectionStateLocked(entry);
    }

    private static PhysicalConnectionState GetPhysicalConnectionStateLocked(RuntimeEntry entry)
    {
        if (entry.IsFaulted)
            return PhysicalConnectionState.Quarantined;
        if (entry.IsClosing)
            return PhysicalConnectionState.Closing;
        if (entry.IsClosed)
            return PhysicalConnectionState.Closed;
        return entry.ReferenceCount > 0 ? PhysicalConnectionState.SharedInUse : PhysicalConnectionState.Unknown;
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
/// <summary>
/// 代表调用方持有的一次 Modbus 连接租约，并在释放时归还运行时引用。
/// </summary>

    internal sealed class Lease : IAsyncDisposable
    {
        private readonly ModbusConnectionRuntime _owner;
        private readonly RuntimeEntry _entry;
        private int _released;
        internal PhysicalConnectionState PhysicalConnectionState =>
            Volatile.Read(ref _released) == 0 ? PhysicalConnectionState.Unknown : _owner.GetPhysicalConnectionState(_entry);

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
/// <summary>
/// 维护同一设备共享的 Modbus 客户端、连接任务和活跃租约计数。
/// </summary>

    internal sealed class RuntimeEntry(string key, Connection connection)
    {
        public string Key { get; } = key;
        public Connection Connection { get; } = connection;
        public ModbusSession Session { get; } = new();
        public ConnectionRequestScheduler Scheduler { get; } = new();
        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CloseFaulted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? LateCloseCompletion { get; set; }
        public int ReferenceCount { get; set; } = 1;
        public bool IsClosing { get; set; }
        public bool IsFaulted { get; set; }
        public bool IsClosed { get; set; }
    }
}

/// <summary>按先进先出顺序调度共享物理 Modbus 会话上的读写请求，避免总线并发访问造成报文交错。</summary>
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
            // Keep the canceled request's FIFO turn reserved until earlier physical I/O finishes,
            // without forcing the canceled caller to wait for that I/O.
            _ = ReleaseTurnAfterPreviousAsync(previous, turn);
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

    private static async Task ReleaseTurnAfterPreviousAsync(Task previous, TaskCompletionSource turn)
    {
        try { await previous.ConfigureAwait(false); }
        finally { turn.TrySetResult(); }
    }
}
