using System.Collections.Concurrent;
using EdgeGateway.Domain.Connections;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Modbus;
using EdgeGateway.Infrastructure.Communication.Modbus;
using Xunit;

namespace EdgeGateway.Tests.Unit;

public sealed class ModbusConnectionRuntimeTests
{
    [Fact]
    public async Task RtuDevicesOnNormalizedSameSerialPortSharePhysicalSession()
    {
        var runtime = new ModbusConnectionRuntime();
        var devices = new[]
        {
            CreateRtuDevice(1, "COM3"),
            CreateRtuDevice(2, @"\\.\com003"),
            CreateRtuDevice(3, " com3 ")
        };

        var leases = await Task.WhenAll(devices.Select(runtime.AcquireAsync));

        Assert.All(leases, lease => Assert.Same(leases[0].Connection, lease.Connection));

        await leases[0].DisposeAsync();
        Assert.Same(leases[1].Connection, leases[2].Connection);

        foreach (var lease in leases.Skip(1))
            await lease.DisposeAsync();
    }

    [Fact]
    public async Task RtuDevicesWithConflictingSerialSettingsAreRejected()
    {
        var runtime = new ModbusConnectionRuntime();
        var existingLease = await runtime.AcquireAsync(CreateRtuDevice(1, "COM3", baudRate: 9600));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runtime.AcquireAsync(CreateRtuDevice(2, @"\\.\COM3", baudRate: 19200)));

        Assert.Contains("COM3", exception.Message, StringComparison.OrdinalIgnoreCase);
        await existingLease.DisposeAsync();
    }

    [Fact]
    public async Task RequestsForSharedPhysicalSessionRunInFifoOrder()
    {
        var scheduler = new ConnectionRequestScheduler();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new ConcurrentQueue<int>();

        var first = scheduler.ExecuteAsync(async () =>
        {
            order.Enqueue(1);
            started.TrySetResult();
            await releaseFirst.Task;
            return 1;
        }, CancellationToken.None);
        await started.Task;

        var second = scheduler.ExecuteAsync(() =>
        {
            order.Enqueue(2);
            return Task.FromResult(2);
        }, CancellationToken.None);
        var third = scheduler.ExecuteAsync(() =>
        {
            order.Enqueue(3);
            return Task.FromResult(3);
        }, CancellationToken.None);

        Assert.Equal(new[] { 1 }, order.ToArray());
        releaseFirst.TrySetResult();

        await Task.WhenAll(first, second, third);

        Assert.Equal(new[] { 1, 2, 3 }, order.ToArray());
    }

    private static Device CreateRtuDevice(int id, string address, int baudRate = 9600)
    {
        var connection = new Connection
        {
            Id = 100 + id,
            Name = $"RTU connection {id}",
            Protocol = CollectionProtocol.Modbus,
            DriverId = "modbus.rtu",
            ModbusMode = ModbusConnectionMode.Rtu,
            Address = address,
            ModbusBaudRate = baudRate,
            ModbusDataBits = 8,
            ModbusParity = ModbusParity.None,
            ModbusStopBits = ModbusStopBits.One
        };

        return new Device
        {
            Id = id,
            Name = $"RTU device {id}",
            Code = $"rtu-{id}",
            Protocol = CollectionProtocol.Modbus,
            DriverId = "modbus.rtu",
            ModbusMode = ModbusConnectionMode.Rtu,
            Address = address,
            ModbusBaudRate = baudRate,
            ConnectionId = connection.Id,
            Connection = connection
        };
    }
}
