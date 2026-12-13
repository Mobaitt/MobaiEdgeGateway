// 业务说明：本测试模块围绕Modbus 点位地址、寄存器读写与设备连接验证正常流程、异常处理和生命周期边界，确保问题能以自动化场景稳定复现。
using System.Collections.Concurrent;
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Domain.Connections;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Modbus;
using EdgeGateway.Infrastructure.Communication.Modbus;
using Xunit;

namespace EdgeGateway.Tests.Unit;
/// <summary>
/// 验证Modbus 点位地址、寄存器读写与设备连接的关键业务行为，重点覆盖输入边界、失败恢复和并发时的结果一致性。
/// </summary>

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

        var leases = await Task.WhenAll(devices.Select(device => runtime.AcquireAsync(device, CancellationToken.None)));

        Assert.All(leases, lease => Assert.Same(leases[0].Connection, lease.Connection));

        await leases[0].DisposeAsync();
        Assert.Equal(PhysicalConnectionState.SharedInUse, leases[0].PhysicalConnectionState);
        Assert.Same(leases[1].Connection, leases[2].Connection);

        foreach (var lease in leases.Skip(1))
            await lease.DisposeAsync();
        Assert.Equal(PhysicalConnectionState.Closed, leases[^1].PhysicalConnectionState);
    }

    [Fact]
    public async Task RtuDevicesWithConflictingSerialSettingsAreRejected()
    {
        var runtime = new ModbusConnectionRuntime();
        var existingLease = await runtime.AcquireAsync(CreateRtuDevice(1, "COM3", baudRate: 9600), CancellationToken.None);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runtime.AcquireAsync(CreateRtuDevice(2, @"\\.\COM3", baudRate: 19200), CancellationToken.None));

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

    [Fact]
    public async Task CancelledWaiterReturnsPromptlyAndDoesNotBreakFifoForLaterRequests()
    {
        var scheduler = new ConnectionRequestScheduler();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executionOrder = new ConcurrentQueue<int>();
        var first = scheduler.ExecuteAsync(async () =>
        {
            executionOrder.Enqueue(1);
            firstStarted.TrySetResult();
            await releaseFirst.Task;
            return 1;
        }, CancellationToken.None);
        await firstStarted.Task;

        using var cancellation = new CancellationTokenSource();
        var cancelledWaiter = scheduler.ExecuteAsync(() => Task.FromResult(2), cancellation.Token);
        var third = scheduler.ExecuteAsync(() =>
        {
            executionOrder.Enqueue(3);
            return Task.FromResult(3);
        }, CancellationToken.None);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledWaiter.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.Equal(new[] { 1 }, executionOrder.ToArray());
        releaseFirst.TrySetResult();
        await Task.WhenAll(first, third);
        Assert.Equal(new[] { 1, 3 }, executionOrder.ToArray());
    }

    [Fact]
    public async Task SharedConnection_ClosingCanBeCancelledAndPreventsDuplicateLease()
    {
        var runtime = new ModbusConnectionRuntime();
        var device = CreateRtuDevice(1, "COM3");
        var lease = await runtime.AcquireAsync(device, CancellationToken.None);
        var operationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOperation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeOperation = lease.ExecuteAsync(async _ =>
        {
            operationStarted.TrySetResult();
            await releaseOperation.Task;
            return true;
        }, CancellationToken.None);
        await operationStarted.Task;

        var closing = lease.DisposeAsync().AsTask();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runtime.AcquireAsync(CreateRtuDevice(2, @"\\.\com003"), cancellation.Token));
        Assert.False(closing.IsCompleted);

        releaseOperation.TrySetResult();
        await Task.WhenAll(activeOperation, closing).WaitAsync(TimeSpan.FromSeconds(2));
        var replacement = await runtime.AcquireAsync(CreateRtuDevice(3, "COM3"), CancellationToken.None);
        await replacement.DisposeAsync();
    }

    [Fact]
    public async Task SharedConnection_ConcurrentLeaseReleaseIsSafe()
    {
        var runtime = new ModbusConnectionRuntime();
        var leases = await Task.WhenAll(Enumerable.Range(1, 20)
            .Select(id => runtime.AcquireAsync(CreateRtuDevice(id, "COM3"), CancellationToken.None)));

        await Task.WhenAll(leases.Select(lease => lease.DisposeAsync().AsTask()));

        var replacement = await runtime.AcquireAsync(CreateRtuDevice(21, "COM3"), CancellationToken.None);
        await replacement.DisposeAsync();
    }

    [Fact]
    public async Task PhysicalCloseTimeoutNotifiesAllWaitersAndAllowsAcquireAfterLateClose()
    {
        var runtime = new ModbusConnectionRuntime(TimeSpan.FromMilliseconds(100));
        var lease = await runtime.AcquireAsync(CreateRtuDevice(30, "COM8"), CancellationToken.None);
        var operationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOperation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeOperation = lease.ExecuteAsync(async _ =>
        {
            operationStarted.TrySetResult();
            await releaseOperation.Task;
            return true;
        }, CancellationToken.None);
        await operationStarted.Task;

        var closing = lease.DisposeAsync().AsTask();
        var waitingAcquires = Enumerable.Range(0, 5)
            .Select(id => runtime.AcquireAsync(CreateRtuDevice(40 + id, "COM8"), CancellationToken.None))
            .ToArray();

        await Assert.ThrowsAsync<TimeoutException>(() => closing.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(PhysicalConnectionState.Quarantined, lease.PhysicalConnectionState);
        foreach (var waitingAcquire in waitingAcquires)
            await Assert.ThrowsAsync<IOException>(() => waitingAcquire.WaitAsync(TimeSpan.FromSeconds(1)));

        releaseOperation.TrySetResult();
        await activeOperation.WaitAsync(TimeSpan.FromSeconds(2));

        ModbusConnectionRuntime.Lease? replacement = null;
        for (var attempt = 0; attempt < 100 && replacement is null; attempt++)
        {
            try
            {
                replacement = await runtime.AcquireAsync(CreateRtuDevice(50, "COM8"), CancellationToken.None);
            }
            catch (IOException) when (attempt < 99)
            {
                await Task.Delay(10);
            }
        }

        Assert.NotNull(replacement);
        Assert.Equal(PhysicalConnectionState.Closed, lease.PhysicalConnectionState);
        await replacement.DisposeAsync();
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
