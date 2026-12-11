// 业务说明：验证设备采集会话反复启停后及时释放运行实例、队列和连接，避免长期运行累积生命周期资源。
using System.Collections.Concurrent;
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Collection;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Infrastructure.Communication;
using EdgeGateway.Runtime.Collection;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;
using Xunit;

namespace EdgeGateway.Tests.Integration;

/// <summary>覆盖设备采集运行时的大批量重复启停边界。</summary>
public sealed class CollectionLifecycleCapacityTests
{
    private readonly ITestOutputHelper _output;

    public CollectionLifecycleCapacityTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task DeviceRuntimeCanStartAndStopOneThousandTimesWithoutRetainingSessions()
    {
        var strategy = new RepeatedLifecycleStrategy();
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton(strategy));
        var point = await context.AddPointAsync();
        point.Device!.ReconnectEnabled = false;
        point.Device.PollingIntervalMs = 10;
        await context.Db.SaveChangesAsync();
        context.Services.GetRequiredService<CollectionStrategyRegistry>()
            .Register<RepeatedLifecycleStrategy>(CollectionProtocol.Simulator);

        var process = System.Diagnostics.Process.GetCurrentProcess();
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        for (var cycle = 1; cycle <= 1_000; cycle++)
        {
            await context.Collection.StartDeviceTaskByIdAsync(point.DeviceId);
            await strategy.WaitForConnectAsync(cycle).WaitAsync(TimeSpan.FromSeconds(3));
            await context.Collection.StopDeviceAsync(point.DeviceId).WaitAsync(TimeSpan.FromSeconds(3));

            Assert.False(context.Collection.IsDeviceCollecting(point.DeviceId));
            Assert.Empty(context.Collection.GetDeviceRealtimeData(point.DeviceId));
        }

        Assert.Equal(1_000, strategy.ConnectCount);
        Assert.Equal(0, LiveDeviceRuntimeCount(context.Collection));
        process.Refresh();
        stopwatch.Stop();
        var gc = GC.GetGCMemoryInfo();
        _output.WriteLine(
            "循环=1000; OS={0}; .NET={1}; CPU逻辑核={2}; 耗时毫秒={3:F2}; 工作集字节={4}; GC堆字节={5}; GC代数={6}/{7}/{8}",
            Environment.OSVersion, Environment.Version, Environment.ProcessorCount, stopwatch.Elapsed.TotalMilliseconds,
            process.WorkingSet64, gc.HeapSizeBytes, GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
    }

    private static int LiveDeviceRuntimeCount(DataCollectionService collection)
    {
        var runtimeField = typeof(DataCollectionService).GetField("_deviceTasks", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        return (int)runtimeField.FieldType.GetProperty("Count")!.GetValue(runtimeField.GetValue(collection))!;
    }

    /// <summary>为每次连接提供独立屏障，确保测试在真实运行时创建后再执行停止。</summary>
    private sealed class RepeatedLifecycleStrategy : ICollectionStrategy
    {
        private readonly ConcurrentDictionary<int, TaskCompletionSource> _connections = new();
        private int _connectCount;

        public int ConnectCount => Volatile.Read(ref _connectCount);
        public string ProtocolName => "Simulator";
        public bool IsConnected => true;
        public Task ConnectAsync(Device device, CancellationToken cancellationToken = default)
        {
            var cycle = Interlocked.Increment(ref _connectCount);
            _connections.GetOrAdd(cycle, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
            return Task.CompletedTask;
        }

        public Task WaitForConnectAsync(int cycle) =>
            _connections.GetOrAdd(cycle, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<object?> WriteAsync(DataPoint point, object? value, CancellationToken cancellationToken = default) => Task.FromResult(value);
        public async Task ReadAsync(IEnumerable<DataPoint> points, Func<CollectedData, Task> callback, CancellationToken cancellationToken = default)
        {
            foreach (var point in points)
            {
                await callback(new CollectedData
                {
                    DataPointId = point.Id,
                    DeviceId = point.DeviceId,
                    Tag = point.Tag,
                    DataPointName = point.Name,
                    Value = (short)1,
                    Quality = DataQuality.Good,
                    Timestamp = DateTime.UtcNow
                });
            }
        }
    }
}
