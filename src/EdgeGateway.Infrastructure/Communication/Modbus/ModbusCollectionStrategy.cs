// 业务说明：本通信适配模块负责Modbus 点位地址、寄存器读写与设备连接的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Configuration;
using EdgeGateway.Domain.Connections;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Modbus;
using System.IO;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EdgeGateway.Infrastructure.Communication.Modbus;

/// <summary>依据配置协议处理Modbus 设备连接、点位读写和地址映射请求，并把外部结果转换为网关统一的业务结果。 原有设计说明：Modbus TCP/RTU collection and write operations over managed physical sessions.</summary>
public class ModbusCollectionStrategy : ICollectionStrategy, IPollingReader, IVersionedControlStrategy, IPhysicalConnectionStateProvider
{
    private readonly ILogger<ModbusCollectionStrategy> _logger;
    private readonly int _communicationTimeoutMs;
    private readonly ModbusReader _reader;
    private readonly ModbusWriter _writer = new();
    private readonly ModbusConnectionRuntime _connectionRuntime;
    private readonly SemaphoreSlim _leaseLock = new(1, 1);
    private ModbusConnectionRuntime.Lease? _lease;
    private ModbusConnectionRuntime.Lease? _releasedLease;
    private PhysicalConnectionState _lastPhysicalConnectionState = PhysicalConnectionState.NotOwned;

    public ModbusCollectionStrategy(
        ILogger<ModbusCollectionStrategy> logger,
        IOptions<GatewayOptions>? options = null,
        ModbusConnectionRuntime? connectionRuntime = null)
    {
        _logger = logger;
        _communicationTimeoutMs = Math.Clamp(options?.Value.Collection.CommunicationTimeoutMs ?? 5000, 100, 60000);
        _reader = new ModbusReader(logger, new ModbusReadPlanner());
        _connectionRuntime = connectionRuntime ?? new ModbusConnectionRuntime();
    }

    public string ProtocolName => "Modbus";

    public bool IsConnected => Volatile.Read(ref _lease)?.IsConnected ?? false;
    public PhysicalConnectionState PhysicalConnectionState =>
        Volatile.Read(ref _lease) is { } lease
            ? lease.PhysicalConnectionState
            : Volatile.Read(ref _releasedLease)?.PhysicalConnectionState ?? _lastPhysicalConnectionState;

    public async Task ConnectAsync(Device device, CancellationToken cancellationToken = default)
    {
        await _leaseLock.WaitAsync(cancellationToken);
        try
        {
            var connection = device.Connection ?? CreateLegacyConnection(device);
            var current = _lease;
            if (current is not null && current.Matches(connection, device.Id))
            {
                await EnsureConnectedAsync(current, device, cancellationToken);
                return;
            }

            if (current is not null)
            {
                _lease = null;
                await current.DisposeAsync();
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(_communicationTimeoutMs);
            ModbusConnectionRuntime.Lease? next = null;
            try
            {
                next = await _connectionRuntime.AcquireAsync(device, deadline.Token);
                await next.EnsureConnectedAsync(_communicationTimeoutMs, deadline.Token);

                _lease = next;
                _releasedLease = null;
                _lastPhysicalConnectionState = PhysicalConnectionState.Unknown;
                next = null;
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                if (next is not null) await next.DisposeAsync();
                throw new TimeoutException($"连接设备超时（{_communicationTimeoutMs}ms）", ex);
            }
            catch (Exception ex) when (ModbusExceptionClassifier.IsTimeout(ex))
            {
                if (next is not null) await next.DisposeAsync();
                throw new TimeoutException($"连接设备超时（{_communicationTimeoutMs}ms）", ex);
            }
            catch
            {
                if (next is not null) await next.DisposeAsync();
                throw;
            }

            _logger.LogInformation("Modbus device [{DeviceName}] connected via {Mode} connection {ConnectionId}",
                device.Name, connection.ModbusMode, connection.Id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to connect Modbus device [{DeviceName}]", device.Name);
            throw;
        }
        finally
        {
            _leaseLock.Release();
        }
    }

    private async Task EnsureConnectedAsync(ModbusConnectionRuntime.Lease lease, Device device, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_communicationTimeoutMs);
        try
        {
            await lease.EnsureConnectedAsync(_communicationTimeoutMs, deadline.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException($"连接设备超时（{_communicationTimeoutMs}ms）", ex);
        }
        catch (Exception ex) when (ModbusExceptionClassifier.IsTimeout(ex))
        {
            throw new TimeoutException($"连接设备超时（{_communicationTimeoutMs}ms）", ex);
        }
        _logger.LogDebug("Modbus device [{DeviceName}] connection reused", device.Name);
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        await _leaseLock.WaitAsync(cancellationToken);
        try
        {
            var lease = _lease;
            _lease = null;
            if (lease is not null)
            {
                try
                {
                    await lease.DisposeAsync();
                }
                finally
                {
                    _releasedLease = lease;
                    _lastPhysicalConnectionState = lease.PhysicalConnectionState;
                }
            }
            _logger.LogInformation("Modbus connection lease released");
        }
        finally
        {
            _leaseLock.Release();
        }
    }

    public async Task ReadAsync(
        IEnumerable<DataPoint> dataPoints,
        Func<CollectedData, Task> callback,
        CancellationToken cancellationToken = default)
    {
        var result = await ReadBatchAsync(dataPoints.ToArray(), cancellationToken);
        foreach (var sample in result.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await callback(sample);
        }
    }

    public async Task<CollectionResult> ReadBatchAsync(
        IReadOnlyList<DataPoint> dataPoints,
        CancellationToken cancellationToken = default)
    {
        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        var samples = await ExecuteConnectedAsync(
            (master, token) => _reader.ReadAsync(master, dataPoints, token),
            cancellationToken);

        return CollectionResult.Create(
            samples,
            dataPoints.Count,
            IsConnected,
            System.Diagnostics.Stopwatch.GetElapsedTime(startedAt));
    }

    private async Task<T> ExecuteConnectedAsync<T>(
        Func<global::NModbus.IModbusMaster, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken,
        int? expectedConnectionVersion = null)
    {
        var lease = Volatile.Read(ref _lease) ?? throw new IOException("Modbus device is not connected.");
        return await lease.ExecuteAsync(async session =>
        {
            if (expectedConnectionVersion.HasValue &&
                (Volatile.Read(ref _lease) is not { } activeLease ||
                 !ReferenceEquals(activeLease, lease) ||
                 lease.Connection.ConfigurationVersion != expectedConnectionVersion.Value))
                throw new InvalidOperationException("控制请求使用的 Modbus 会话配置已过期，已阻止写入。");

            if (session.Master is not { } master)
                throw new IOException("Modbus device is not connected.");

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(_communicationTimeoutMs);
            // NModbus4 does not accept a cancellation token; interrupting the shared transport
            // releases a blocked request and makes all leases observe the disconnected session.
            using var registration = deadline.Token.Register(session.Interrupt);
            try
            {
                deadline.Token.ThrowIfCancellationRequested();
                var result = await operation(master, deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
                return result;
            }
            catch (Exception ex) when (deadline.IsCancellationRequested)
            {
                session.Disconnect();
                if (cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException("设备操作已取消", ex, cancellationToken);
                throw new TimeoutException($"设备通信超时（{_communicationTimeoutMs}ms）", ex);
            }
            catch (Exception ex) when (ModbusExceptionClassifier.IsTimeout(ex))
            {
                session.Disconnect();
                throw new TimeoutException($"设备通信超时（{_communicationTimeoutMs}ms）", ex);
            }
            catch (Exception ex) when (ModbusExceptionClassifier.IsConnectionLevel(ex))
            {
                session.Disconnect();
                throw;
            }
        }, cancellationToken);
    }

    public Task<object?> WriteAsync(DataPoint dataPoint, object? value, CancellationToken cancellationToken = default) =>
        ExecuteConnectedAsync((master, _) => _writer.WriteAsync(master, dataPoint, value), cancellationToken);

    public Task<object?> WriteAsync(DataPoint dataPoint, object? value, int expectedConnectionVersion, CancellationToken cancellationToken = default) =>
        ExecuteConnectedAsync((master, _) => _writer.WriteAsync(master, dataPoint, value), cancellationToken, expectedConnectionVersion);

    private static Connection CreateLegacyConnection(Device device) => new()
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
        ModbusStopBits = device.ModbusStopBits
    };
}
