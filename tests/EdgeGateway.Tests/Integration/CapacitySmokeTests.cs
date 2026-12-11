using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Modbus;
using EdgeGateway.Infrastructure.Communication.Modbus;
using EdgeGateway.Infrastructure.Communication.Simulator;
using Xunit;
using System.Net;
using System.Net.Sockets;
using NModbus;
using NModbus.Data;
using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace EdgeGateway.Tests;

public sealed class CapacitySmokeTests
{
    [Fact]
    public async Task Simulator_reads_10000_points_in_one_cycle()
    {
        var strategy = new SimulatorCollectionStrategy(NullLogger<SimulatorCollectionStrategy>.Instance, new SimulatorValueStore());
        var device = new Device
        {
            Id = 9001,
            Code = "capacity-device",
            Name = "Capacity Device",
            Protocol = CollectionProtocol.Simulator,
            IsEnabled = true
        };

        var points = Enumerable.Range(0, 10_000)
            .Select(index => new DataPoint
            {
                Id = index + 1,
                DeviceId = device.Id,
                Device = device,
                Name = $"Point {index}",
                Tag = $"capacity.point.{index}",
                Address = index.ToString(),
                DataType = DataValueType.Float32,
                RegisterLength = 2,
                IsEnabled = true
            })
            .ToList();

        await strategy.ConnectAsync(device);
        try
        {
            var count = 0;
            var stopwatch = Stopwatch.StartNew();

            await strategy.ReadAsync(points, _ => { Interlocked.Increment(ref count); return Task.CompletedTask; });

            stopwatch.Stop();
            Assert.Equal(10_000, count);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5),
                $"10,000 点 Simulator 采集耗时 {stopwatch.ElapsedMilliseconds}ms，超过 5 秒上限。");
        }
        finally
        {
            await strategy.DisconnectAsync();
        }
    }
    [Fact]
    public async Task ModbusTcp_reads_10000_float_points_in_protocol_limited_batches()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var factory = new ModbusFactory();
        ISlaveDataStore dataStore = new SlaveDataStore();
        dataStore.HoldingRegisters.WritePoints(
            0,
            Enumerable.Range(0, 20_000).Select(index => (ushort)(index % ushort.MaxValue)).ToArray());
        var slaveNetwork = factory.CreateSlaveNetwork(listener);
        slaveNetwork.AddSlave(factory.CreateSlave(1, dataStore));
        var listenTask = Task.Run(() => slaveNetwork.ListenAsync());
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var strategy = new ModbusCollectionStrategy(NullLogger<ModbusCollectionStrategy>.Instance);
        var device = new Device
        {
            Id = 9002,
            Code = "modbus-capacity-device",
            Name = "Modbus Capacity Device",
            Protocol = CollectionProtocol.Modbus,
            Address = IPAddress.Loopback.ToString(),
            Port = port,
            IsEnabled = true
        };

        var points = Enumerable.Range(0, 10_000)
            .Select(index => new DataPoint
            {
                Id = index + 1,
                DeviceId = device.Id,
                Device = device,
                Name = $"Point {index}",
                Tag = $"modbus.capacity.point.{index}",
                Address = new ModbusAddress(3, (ushort)(index * 2)).ToString(),
                DataType = DataValueType.Float32,
                RegisterLength = 2,
                ModbusSlaveId = 1,
                IsEnabled = true
            })
            .ToList();

        await strategy.ConnectAsync(device);
        try
        {
            var count = 0;
            var stopwatch = Stopwatch.StartNew();
            await strategy.ReadAsync(points, _ => { Interlocked.Increment(ref count); return Task.CompletedTask; });
            stopwatch.Stop();

            Assert.Equal(10_000, count);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15),
                $"10,000 点 Modbus TCP 采集耗时 {stopwatch.ElapsedMilliseconds}ms，超过 15 秒上限。");
        }
        finally
        {
            await strategy.DisconnectAsync();
            slaveNetwork.Dispose();
            listener.Stop();
            await Task.WhenAny(listenTask, Task.Delay(TimeSpan.FromSeconds(2)));
        }
    }
}
