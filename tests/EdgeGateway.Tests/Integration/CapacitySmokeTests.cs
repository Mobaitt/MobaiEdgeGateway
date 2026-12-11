// 业务说明：本测试模块围绕网关业务规则、异常处理与运行生命周期验证正常流程、异常处理和生命周期边界，确保问题能以自动化场景稳定复现。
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
using Xunit.Abstractions;

namespace EdgeGateway.Tests;
/// <summary>
/// 验证网关业务规则、异常处理与运行生命周期的关键业务行为，重点覆盖输入边界、失败恢复和并发时的结果一致性。
/// </summary>

public sealed class CapacitySmokeTests
{
    private readonly ITestOutputHelper _output;

    public CapacitySmokeTests(ITestOutputHelper output) => _output = output;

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
            WriteCapacityObservation("simulator", points.Count, stopwatch.Elapsed);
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
            WriteCapacityObservation("modbus-tcp-loopback", points.Count, stopwatch.Elapsed);
        }
        finally
        {
            await strategy.DisconnectAsync();
            slaveNetwork.Dispose();
            listener.Stop();
            await Task.WhenAny(listenTask, Task.Delay(TimeSpan.FromSeconds(2)));
        }
    }

    [Theory]
    [InlineData(10, 100)]
    [InlineData(50, 200)]
    [InlineData(100, 500)]
    public async Task Simulator_capacity_matrix_records_observations(int deviceCount, int pointsPerDevice)
    {
        var strategy = new SimulatorCollectionStrategy(NullLogger<SimulatorCollectionStrategy>.Instance, new SimulatorValueStore());
        var totalPoints = deviceCount * pointsPerDevice;
        var stopwatch = Stopwatch.StartNew();
        var count = 0;

        for (var deviceIndex = 0; deviceIndex < deviceCount; deviceIndex++)
        {
            var device = new Device
            {
                Id = 20_000 + deviceIndex,
                Code = $"matrix-device-{deviceIndex}",
                Name = $"Matrix Device {deviceIndex}",
                Protocol = CollectionProtocol.Simulator,
                IsEnabled = true
            };
            var points = Enumerable.Range(0, pointsPerDevice)
                .Select(pointIndex => new DataPoint
                {
                    Id = deviceIndex * pointsPerDevice + pointIndex + 1,
                    DeviceId = device.Id,
                    Device = device,
                    Name = $"Point {pointIndex}",
                    Tag = $"matrix.{deviceIndex}.{pointIndex}",
                    Address = pointIndex.ToString(),
                    DataType = DataValueType.Float32,
                    RegisterLength = 2,
                    IsEnabled = true
                })
                .ToArray();

            await strategy.ConnectAsync(device);
            await strategy.ReadAsync(points, _ => { Interlocked.Increment(ref count); return Task.CompletedTask; });
            await strategy.DisconnectAsync();
        }

        stopwatch.Stop();
        Assert.Equal(totalPoints, count);
        WriteCapacityObservation($"simulator-matrix-{deviceCount}x{pointsPerDevice}", count, stopwatch.Elapsed);
    }

    /// <summary>记录负载样本的机器环境和耗时，测量结果供基准分析，不虚构固定吞吐门槛。</summary>
    private void WriteCapacityObservation(string scenario, int pointCount, TimeSpan elapsed)
    {
        using var process = Process.GetCurrentProcess();
        var gc = GC.GetGCMemoryInfo();
        ThreadPool.GetAvailableThreads(out var workerThreads, out var completionPortThreads);
        _output.WriteLine(
            "场景={0}; 点位={1}; 耗时毫秒={2}; OS={3}; .NET={4}; CPU逻辑核={5}; 工作集字节={6}; GC堆字节={7}; GC代数={8}/{9}/{10}; 可用线程池={11}/{12}",
            scenario,
            pointCount,
            elapsed.TotalMilliseconds.ToString("F2", System.Globalization.CultureInfo.InvariantCulture),
            Environment.OSVersion,
            Environment.Version,
            Environment.ProcessorCount,
            process.WorkingSet64,
            gc.HeapSizeBytes,
            GC.CollectionCount(0),
            GC.CollectionCount(1),
            GC.CollectionCount(2),
            workerThreads,
            completionPortThreads);
    }
}
