// 业务说明：本测试模块围绕设备采集、数据处理与实时快照验证正常流程、异常处理和生命周期边界，确保问题能以自动化场景稳定复现。
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Abstractions.Sending;
using EdgeGateway.Application.Abstractions.Rules;
using EdgeGateway.Application.Collection;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Configuration;
using EdgeGateway.Application.Rules.Models;
using EdgeGateway.Application.Sending.Models;
using EdgeGateway.Runtime.Collection;
using EdgeGateway.Domain.Channels;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Infrastructure.Communication;
using EdgeGateway.Infrastructure.Communication.Modbus;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace EdgeGateway.Tests;
/// <summary>
/// 验证设备采集、数据处理与实时快照的关键业务行为，重点覆盖输入边界、失败恢复和并发时的结果一致性。
/// </summary>

public class CollectionReliabilityTests
{
    [Fact]
    public async Task ShutdownBarrierRejectsNewDeviceRuntimeAndControlReadback()
    {
        var strategy = new BarrierCollectionStrategy();
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton(strategy));
        var point = await context.AddPointAsync();
        context.Services.GetRequiredService<CollectionStrategyRegistry>().Register<BarrierCollectionStrategy>(CollectionProtocol.Simulator);

        context.Collection.BeginShutdown();
        await context.Collection.StartDeviceTaskByIdAsync(point.DeviceId);

        Assert.False(context.Collection.IsDeviceCollecting(point.DeviceId));
        Assert.Equal(0, strategy.ConnectCount);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            context.Collection.OverrideDataPointValueAsync(point, (short)7, point.Device!.Code));
    }

    [Fact]
    public async Task ShutdownWaitsForControlReadbackAcceptedBeforeBarrier()
    {
        var rules = new BlockingFirstRuleEngine();
        await using var context = await GatewayTestContext.CreateAsync(services =>
        {
            services.RemoveAll<IRuleEngine>();
            services.AddSingleton<IRuleEngine>(rules);
        });
        var point = await context.AddPointAsync();

        var acceptedControl = context.Collection.OverrideDataPointValueAsync(point, (short)19, point.Device!.Code);
        await rules.FirstExecutionStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        context.Collection.BeginShutdown();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            context.Collection.OverrideDataPointValueAsync(point, (short)20, point.Device.Code));

        var stop = context.Collection.StopAllAsync();
        Assert.False(stop.IsCompleted);

        rules.ReleaseFirstExecution.TrySetResult();
        await acceptedControl.WaitAsync(TimeSpan.FromSeconds(3));
        await stop.WaitAsync(TimeSpan.FromSeconds(3));

        var snapshot = Assert.Single(context.Collection.GetDeviceSnapshotData(point.DeviceId));
        Assert.Equal((short)19, snapshot.Value);
    }

    [Fact]
    public async Task ShutdownKeepsAnAdmittedDeviceControlAliveThroughFinalReadback()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var point = await context.AddPointAsync();
        using var controlOperation = context.Collection.BeginControlOperation(point.DeviceId);

        context.Collection.BeginShutdown();
        Assert.Throws<InvalidOperationException>(() => context.Collection.BeginControlOperation(point.DeviceId));
        var stop = context.Collection.StopAllAsync();
        Assert.False(stop.IsCompleted);

        await context.Collection.OverrideDataPointValueAsync(point, (short)27, point.Device!.Code, controlOperation: controlOperation);
        controlOperation.Dispose();
        await stop.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal((short)27, Assert.Single(context.Collection.GetDeviceSnapshotData(point.DeviceId)).Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GatewayShutdown_FinalSnapshotIsClearedOnlyAfterChannelAcceptance(bool acceptsSnapshot)
    {
        var store = new FinalSnapshotReliableStore(acceptsSnapshot);
        var sender = new RecordingSend();
        await using var context = await GatewayTestContext.CreateAsync(services =>
        {
            services.AddSingleton<IReliableMessageStore>(store);
            services.AddSingleton(sender);
        });
        var point = await context.AddPointAsync();
        context.Services.GetRequiredService<SendStrategyRegistry>().Register<RecordingSend>(SendProtocol.LocalFile);
        var channel = new Channel
        {
            Code = "final-snapshot",
            Name = "Final snapshot",
            Protocol = SendProtocol.LocalFile,
            Endpoint = "unused",
            IsEnabled = true,
            EnableOfflineStorage = true
        };
        context.Db.Channels.Add(channel);
        await context.Db.SaveChangesAsync();
        context.Db.ChannelDataPointMappings.Add(new ChannelDataPointMapping { ChannelId = channel.Id, DataPointId = point.Id, IsEnabled = true });
        await context.Db.SaveChangesAsync();
        await context.Sender.InitializeChannelsAsync();
        await context.Collection.OverrideDataPointValueAsync(point, (short)23, point.Device!.Code);

        if (acceptsSnapshot)
            await context.Collection.StopAggregatorAsync(flushFinalSnapshot: true);
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => context.Collection.StopAggregatorAsync(flushFinalSnapshot: true));

        Assert.Equal(acceptsSnapshot, context.Collection.GetDeviceSnapshotData(point.DeviceId).Count == 0);
        Assert.Equal(acceptsSnapshot ? 1 : 0, store.Messages.Count);
    }

    [Fact]
    public async Task SlowRules_DoNotAffectCommunicationSuccess()
    {
        var rules = new BlockingFirstRuleEngine();
        var strategy = new ContinuousCollectionStrategy();
        await using var context = await GatewayTestContext.CreateAsync(services =>
        {
            services.RemoveAll<IRuleEngine>();
            services.AddSingleton<IRuleEngine>(rules);
            services.AddSingleton(strategy);
        });
        var point = await context.AddPointAsync();
        point.Device!.PollingIntervalMs = 25;
        await context.Db.SaveChangesAsync();
        context.Services.GetRequiredService<CollectionStrategyRegistry>().Register<ContinuousCollectionStrategy>(CollectionProtocol.Simulator);

        await context.Collection.StartDeviceTaskByIdAsync(point.DeviceId);
        try
        {
            await rules.FirstExecutionStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await strategy.SecondReadCompleted.Task.WaitAsync(TimeSpan.FromSeconds(3));

            var runtime = context.Collection.GetDeviceRuntimeStatus(point.DeviceId);
            Assert.NotNull(runtime.LastReadAt);
            Assert.Null(runtime.LastFailureAt);
            Assert.Equal(0, runtime.ConsecutiveReadFailures);
        }
        finally
        {
            rules.ReleaseFirstExecution.TrySetResult();
            await context.Collection.StopDeviceAsync(point.DeviceId);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SilentPeerIsInterruptedByDeadlineOrCallerCancellation(bool write, bool callerCancellation)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var options = Options.Create(new GatewayOptions { Collection = new CollectionOptions { CommunicationTimeoutMs = callerCancellation ? 5000 : 150 } });
        var strategy = new ModbusCollectionStrategy(NullLogger<ModbusCollectionStrategy>.Instance, options);
        var accepting = listener.AcceptTcpClientAsync();
        await strategy.ConnectAsync(new Device { Name = "Silent", Address = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port });
        using var peer = await accepting; // 接收 TCP 连接，但故意不返回 Modbus 响应。
        using var cancellation = new CancellationTokenSource();
        if (callerCancellation) cancellation.CancelAfter(50);
        var point = new DataPoint { Address = "40001", DataType = DataValueType.Int16 };
        var operation = write ? strategy.WriteAsync(point, (short)42, cancellation.Token)
            : strategy.ReadAsync([point], _ => Task.CompletedTask, cancellation.Token);
        if (callerCancellation)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(TimeSpan.FromSeconds(2)));
        else
            await Assert.ThrowsAsync<TimeoutException>(() => operation.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(strategy.IsConnected);
        await strategy.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task ExpiredSampleIsBadInPageAndActualSendPackage()
    {
        var clock = new ManualTimeProvider();
        var recorder = new RecordingSend();
        await using var context = await GatewayTestContext.CreateAsync(services => {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton(recorder);
        });
        var point = await context.AddPointAsync();
        context.Services.GetRequiredService<SendStrategyRegistry>().Register<RecordingSend>(SendProtocol.LocalFile);
        var channel = new Channel { Code = "freshness", Name = "Freshness", Protocol = SendProtocol.LocalFile, Endpoint = "unused", IsEnabled = true };
        context.Db.Channels.Add(channel);
        await context.Db.SaveChangesAsync();
        context.Db.ChannelDataPointMappings.Add(new ChannelDataPointMapping { ChannelId = channel.Id, DataPointId = point.Id, IsEnabled = true });
        await context.Db.SaveChangesAsync();
        await context.Sender.InitializeChannelsAsync();
        await context.Collection.OverrideDataPointValueAsync(point, (short)42, "test");
        var timestamp = Assert.Single(context.Collection.GetDeviceRealtimeData(point.DeviceId)).Timestamp;
        clock.Advance(TimeSpan.FromSeconds(31));
        var stale = Assert.Single(context.Collection.GetDeviceRealtimeData(point.DeviceId));
        Assert.Null(stale.Value);
        Assert.Equal(DataQuality.Bad, stale.Quality);
        Assert.Equal(timestamp, stale.Timestamp);
        Assert.Contains("过期", stale.ErrorMessage);
        await (Task)typeof(DataCollectionService).GetMethod("FlushSnapshotAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(context.Collection, [CancellationToken.None])!;
        await recorder.Sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var sent = Assert.Single(recorder.Values);
        Assert.Null(sent.Value);
        Assert.Equal(DataQuality.Bad, sent.Quality);
    }

    [Fact]
    public async Task TransportFailureInvalidatesLastGoodSampleImmediately()
    {
        var strategy = new FailingAfterFirstRead();
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton(strategy));
        var point = await context.AddPointAsync();
        point.Device!.PollingIntervalMs = 10;
        await context.Db.SaveChangesAsync();
        context.Services.GetRequiredService<CollectionStrategyRegistry>().Register<FailingAfterFirstRead>(CollectionProtocol.Simulator);
        await context.Collection.StartDeviceTaskByIdAsync(point.DeviceId);
        try
        {
            await strategy.Failed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            CollectedData? observed = null;
            for (var attempt = 0; attempt < 100; attempt++)
            {
                observed = context.Collection.GetDeviceRealtimeData(point.DeviceId).SingleOrDefault();
                if (observed?.Quality == DataQuality.Bad) break;
                await Task.Delay(10);
            }
            Assert.NotNull(observed);
            Assert.Null(observed.Value);
            Assert.Equal(DataQuality.Bad, observed.Quality);
            Assert.Contains("Disconnected", observed.ErrorMessage);
            Assert.Null(Assert.Single(context.Collection.GetDeviceSnapshotData(point.DeviceId)).Value);
        }
        finally { await context.Collection.StopDeviceAsync(point.DeviceId); }
    }

    [Fact]
    public void RuntimeHasNoPersistenceOrProtocolImplementationDependency()
    {
        var dependencies = typeof(DataCollectionService).Assembly.GetReferencedAssemblies().Select(assembly => assembly.Name!).ToArray();
        Assert.DoesNotContain(dependencies, name => name.Contains("Infrastructure") || name.Contains("EntityFrameworkCore") || name.Contains("Sqlite") || name.Contains("NModbus") || name.Contains("Newtonsoft"));
    }

    /// <summary>为规则处理背压测试阻塞首条样本，模拟业务规则耗时而不影响驱动读操作。</summary>
    private sealed class BlockingFirstRuleEngine : IRuleEngine
    {
        private int _executionCount;
        public TaskCompletionSource FirstExecutionStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirstExecution { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void SetDataSnapshotGetter(Func<string, object?> getDataSnapshot) { }
        public Task<int?> GetReadTimeoutMsAsync(int deviceId, IReadOnlyCollection<int> dataPointIds) => Task.FromResult<int?>(null);
        public async Task<RuleExecutionResult> ExecuteRulesAsync(CollectedData data, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _executionCount) == 1)
            {
                FirstExecutionStarted.TrySetResult();
                await ReleaseFirstExecution.Task.WaitAsync(cancellationToken);
            }
            return RuleExecutionResult.Ok(data.Value);
        }
        public Task<List<RuleExecutionResult>> ExecuteRulesBatchAsync(IEnumerable<CollectedData> dataList, CancellationToken cancellationToken = default) =>
            Task.FromResult(dataList.Select(data => RuleExecutionResult.Ok(data.Value)).ToList());
        public Task LoadRulesCacheAsync() => Task.CompletedTask;
        public Task RefreshRulesCacheAsync() => Task.CompletedTask;
        public void InvalidateDataPointRulesCache(int dataPointId) { }
        public void InvalidateDeviceRulesCache(int deviceId) { }
    }

    /// <summary>用于确认关闭屏障建立后设备策略不会被解析或连接的测试驱动。</summary>
    private sealed class BarrierCollectionStrategy : ICollectionStrategy
    {
        private int _connectCount;
        public int ConnectCount => Volatile.Read(ref _connectCount);
        public string ProtocolName => "Simulator";
        public bool IsConnected => false;
        public Task ConnectAsync(Device device, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _connectCount);
            return Task.CompletedTask;
        }
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<object?> WriteAsync(DataPoint point, object? value, CancellationToken cancellationToken = default) => Task.FromResult(value);
        public Task ReadAsync(IEnumerable<DataPoint> points, Func<CollectedData, Task> callback, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    /// <summary>持续返回正常设备采样，并以屏障暴露第二轮通信完成时点。</summary>
    private sealed class ContinuousCollectionStrategy : ICollectionStrategy
    {
        private int _readCount;
        public string ProtocolName => "Simulator";
        public bool IsConnected => true;
        public TaskCompletionSource SecondReadCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task ConnectAsync(Device device, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<object?> WriteAsync(DataPoint point, object? value, CancellationToken cancellationToken = default) => Task.FromResult(value);
        public async Task ReadAsync(IEnumerable<DataPoint> points, Func<CollectedData, Task> callback, CancellationToken cancellationToken = default)
        {
            var read = Interlocked.Increment(ref _readCount);
            foreach (var point in points)
                await callback(new CollectedData
                {
                    DataPointId = point.Id,
                    DeviceId = point.DeviceId,
                    Tag = point.Tag,
                    Value = (short)read,
                    Quality = DataQuality.Good,
                    Timestamp = DateTime.UtcNow
                });
            if (read >= 2)
                SecondReadCompleted.TrySetResult();
        }
    }

    /// <summary>控制最终快照持久化是否被接受，并保留已提交消息供停机边界断言。</summary>
    private sealed class FinalSnapshotReliableStore(bool accepts) : IReliableMessageStore
    {
        private readonly List<ReliableQueueMessage> _messages = [];
        public IReadOnlyList<ReliableQueueMessage> Messages => _messages.ToArray();
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> EnqueueAsync(ReliableQueueMessage message, long maxStorageBytes, TimeSpan terminalRetention, CancellationToken cancellationToken = default)
        {
            if (accepts)
                _messages.Add(message);
            return Task.FromResult(accepts);
        }
        public Task<ReliableQueueMessage?> ClaimNextAsync(int channelId, DateTimeOffset now, DateTimeOffset leaseUntil, int maxRetries, CancellationToken cancellationToken = default) => Task.FromResult<ReliableQueueMessage?>(null);
        public Task MarkAcknowledgedAsync(string messageId, DateTimeOffset acknowledgedAt, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MarkExpiredAsync(string messageId, string reason, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ScheduleRetryAsync(string messageId, int retryCount, int maxRetries, DateTimeOffset nextRetryAt, string error, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ExpireChannelAsync(int channelId, string reason, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CleanupAsync(DateTimeOffset now, TimeSpan terminalRetention, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ReliableQueueStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ReliableQueueStatistics(_messages.Count, 0, 0, 0, 0));
        public Task CheckpointAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
/// <summary>
/// 为设备采集、数据处理与实时快照场景提供测试夹具或替身，帮助验证边界行为而不依赖真实设备。
/// </summary>

    public sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }
/// <summary>
/// 为设备采集、数据处理与实时快照场景提供测试夹具或替身，帮助验证边界行为而不依赖真实设备。
/// </summary>

    public sealed class RecordingSend : ISendStrategy
    {
        public List<CollectedData> Values { get; } = [];
        public TaskCompletionSource<CollectedData> Sent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ProtocolName => "LocalFile";
        public Task InitializeAsync(Channel channel, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<SendResult> SendAsync(SendPackage package, CancellationToken cancellationToken = default)
        {
            var values = package.DataList.ToList();
            Values.AddRange(values);
            if (values.Count > 0) Sent.TrySetResult(values[0]);
            return Task.FromResult(SendResult.Success(values.Count));
        }
        public Task DisposeAsync() => Task.CompletedTask;
    }
/// <summary>
/// 为设备采集、数据处理与实时快照场景提供测试夹具或替身，帮助验证边界行为而不依赖真实设备。
/// </summary>

    public sealed class FailingAfterFirstRead : ICollectionStrategy
    {
        private int _reads;
        public TaskCompletionSource Failed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ProtocolName => "Simulator";
        public bool IsConnected => true;
        public Task ConnectAsync(Device device, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<object?> WriteAsync(DataPoint point, object? value, CancellationToken cancellationToken = default) => Task.FromResult(value);
        public async Task ReadAsync(IEnumerable<DataPoint> points, Func<CollectedData, Task> callback, CancellationToken cancellationToken = default)
        {
            if (++_reads > 1) { Failed.TrySetResult(); throw new IOException("Disconnected"); }
            foreach (var point in points) await callback(new CollectedData { DataPointId = point.Id, DeviceId = point.DeviceId, Tag = point.Tag, Value = (short)42 });
        }
    }
}
