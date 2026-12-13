// 业务说明：本测试模块围绕设备配置、运行状态与生命周期验证正常流程、异常处理和生命周期边界，确保问题能以自动化场景稳定复现。
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Abstractions.Rules;
using EdgeGateway.Application.Collection;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Rules.Models;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Infrastructure.Communication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace EdgeGateway.Tests;
/// <summary>
/// 验证设备配置、运行状态与生命周期的关键业务行为，重点覆盖输入边界、失败恢复和并发时的结果一致性。
/// </summary>

public class DeviceRuntimeLifecycleTests
{
    [Fact]
    public async Task DeviceMutationClosesControlAdmissionAndDrainsQueuedCommands()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var point = await context.AddPointAsync();
        var first = await context.Collection.AcquireControlOperationAsync(point.DeviceId);
        var queued = context.Collection.AcquireControlOperationAsync(point.DeviceId).AsTask();

        var mutationTask = context.Collection.BeginDeviceMutationAsync(point.DeviceId).AsTask();
        first.Dispose();

        await Assert.ThrowsAsync<InvalidOperationException>(() => queued);
        using var mutation = await mutationTask.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await context.Collection.AcquireControlOperationAsync(point.DeviceId);
        });

        mutation.Dispose();
        using var nextControl = await context.Collection.AcquireControlOperationAsync(point.DeviceId);
    }

    [Fact]
    public async Task StopWaitsForDisconnectBeforeAllowingAnotherSession()
    {
        var strategy = new BlockingCollectionStrategy();
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton(strategy));
        var point = await context.AddPointAsync();
        point.Device!.PollingIntervalMs = 10_000;
        await context.Db.SaveChangesAsync();
        context.Services.GetRequiredService<CollectionStrategyRegistry>()
            .Register<BlockingCollectionStrategy>(CollectionProtocol.Simulator);

        await context.Collection.StartDeviceTaskByIdAsync(point.DeviceId);
        await strategy.FirstReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var stopping = context.Collection.StopDeviceAsync(point.DeviceId);
        await strategy.DisconnectStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var starting = context.Collection.StartDeviceTaskByIdAsync(point.DeviceId);

        Assert.False(stopping.IsCompleted);
        Assert.False(starting.IsCompleted);
        Assert.Equal(1, strategy.MaximumConcurrentSessions);

        strategy.AllowDisconnect.TrySetResult();
        await stopping.WaitAsync(TimeSpan.FromSeconds(3));
        await starting.WaitAsync(TimeSpan.FromSeconds(3));
        await strategy.SecondReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(1, strategy.MaximumConcurrentSessions);
        Assert.Equal(1, strategy.ActiveSessions);
        await context.Collection.StopDeviceAsync(point.DeviceId);
    }

    [Fact]
    public async Task InFlightSampleFromPreviousPointConfigurationIsIgnored()
    {
        var strategy = new DelayedCallbackStrategy();
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton(strategy));
        var point = await context.AddPointAsync();
        point.Device!.PollingIntervalMs = 10_000;
        await context.Db.SaveChangesAsync();
        context.Services.GetRequiredService<CollectionStrategyRegistry>()
            .Register<DelayedCallbackStrategy>(CollectionProtocol.Simulator);

        await context.Collection.StartDeviceTaskByIdAsync(point.DeviceId);
        await strategy.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        point.Address = "40002";
        await context.Db.SaveChangesAsync();
        await context.Collection.RefreshDeviceDataPointsAsync(point.DeviceId);

        strategy.ReleaseRead.TrySetResult();
        await strategy.CallbackCompleted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Empty(context.Collection.GetDeviceRealtimeData(point.DeviceId));
        Assert.Empty(context.Collection.GetDeviceSnapshotData(point.DeviceId));
        await context.Collection.StopDeviceAsync(point.DeviceId);
    }

    [Fact]
    public async Task StopAllWaitsForDeviceDisconnectBeforeReturning()
    {
        var strategy = new BlockingCollectionStrategy();
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton(strategy));
        var point = await context.AddPointAsync();
        context.Services.GetRequiredService<CollectionStrategyRegistry>()
            .Register<BlockingCollectionStrategy>(CollectionProtocol.Simulator);

        await context.Collection.StartDeviceTaskByIdAsync(point.DeviceId);
        await strategy.FirstReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var stopping = context.Collection.StopAllAsync();
        await strategy.DisconnectStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(stopping.IsCompleted);

        strategy.AllowDisconnect.TrySetResult();
        await stopping.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(context.Collection.IsDeviceCollecting(point.DeviceId));
        Assert.Equal(0, strategy.ActiveSessions);
    }

    [Fact]
    public async Task UnexpectedRuleEngineFailureMarksSampleBadAndDoesNotPassThroughValue()
    {
        await using var context = await GatewayTestContext.CreateAsync(services =>
        {
            services.RemoveAll<IRuleEngine>();
            services.AddSingleton<IRuleEngine, ThrowingRuleEngine>();
        });
        var point = await context.AddPointAsync();

        await context.Collection.OverrideDataPointValueAsync(point, (short)42, point.Device!.Code);

        var observed = Assert.Single(context.Collection.GetDeviceRealtimeData(point.DeviceId));
        var sendable = Assert.Single(context.Collection.GetDeviceSnapshotData(point.DeviceId));
        Assert.Null(observed.Value);
        Assert.Equal(DataQuality.Bad, observed.Quality);
        Assert.Contains("规则执行失败", observed.ErrorMessage);
        Assert.Null(sendable.Value);
        Assert.Equal(DataQuality.Bad, sendable.Quality);
    }
/// <summary>
/// 按配置协议完成设备配置、运行状态与生命周期交互，并将外部通信结果转换为网关统一业务结果。
/// </summary>

    private sealed class BlockingCollectionStrategy : ICollectionStrategy
    {
        private int _readCount;
        private int _activeSessions;
        private int _maximumConcurrentSessions;
        private int _disconnectStarted;
        private int _connected;

        public TaskCompletionSource FirstReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DisconnectStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowDisconnect { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ProtocolName => "Simulator";
        public bool IsConnected => Volatile.Read(ref _connected) != 0;
        public int ActiveSessions => Volatile.Read(ref _activeSessions);
        public int MaximumConcurrentSessions => Volatile.Read(ref _maximumConcurrentSessions);

        public Task ConnectAsync(Device device, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _connected, 1) == 0)
            {
                var active = Interlocked.Increment(ref _activeSessions);
                UpdateMaximum(active);
            }
            return Task.CompletedTask;
        }

        public async Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _disconnectStarted, 1) == 0)
            {
                DisconnectStarted.TrySetResult();
                await AllowDisconnect.Task.WaitAsync(cancellationToken);
            }

            if (Interlocked.Exchange(ref _connected, 0) != 0)
                Interlocked.Decrement(ref _activeSessions);
        }

        public async Task ReadAsync(IEnumerable<DataPoint> dataPoints, Func<CollectedData, Task> callback, CancellationToken cancellationToken = default)
        {
            var read = Interlocked.Increment(ref _readCount);
            if (read == 1) FirstReadStarted.TrySetResult();
            if (read > 1) SecondReadStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        public Task<object?> WriteAsync(DataPoint dataPoint, object? value, CancellationToken cancellationToken = default) =>
            Task.FromResult(value);

        private void UpdateMaximum(int active)
        {
            int current;
            while (active > (current = Volatile.Read(ref _maximumConcurrentSessions)) &&
                   Interlocked.CompareExchange(ref _maximumConcurrentSessions, active, current) != current)
            {
            }
        }
    }
/// <summary>
/// 按配置协议完成设备配置、运行状态与生命周期交互，并将外部通信结果转换为网关统一业务结果。
/// </summary>

    private sealed class DelayedCallbackStrategy : ICollectionStrategy
    {
        private Device? _device;

        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CallbackCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ProtocolName => "Simulator";
        public bool IsConnected => _device != null;
        public Task ConnectAsync(Device device, CancellationToken cancellationToken = default)
        {
            _device = device;
            return Task.CompletedTask;
        }
        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            _device = null;
            return Task.CompletedTask;
        }
        public async Task ReadAsync(IEnumerable<DataPoint> dataPoints, Func<CollectedData, Task> callback, CancellationToken cancellationToken = default)
        {
            var point = dataPoints.Single();
            ReadStarted.TrySetResult();
            await ReleaseRead.Task.WaitAsync(cancellationToken);
            await callback(new CollectedData
            {
                DataPointId = point.Id,
                DeviceId = point.DeviceId,
                Tag = point.Tag,
                DataPointName = point.Name,
                DeviceName = _device?.Code ?? string.Empty,
                Value = (short)99,
                Quality = DataQuality.Good,
                Timestamp = DateTime.UtcNow
            });
            CallbackCompleted.TrySetResult();
        }
        public Task<object?> WriteAsync(DataPoint dataPoint, object? value, CancellationToken cancellationToken = default) =>
            Task.FromResult(value);
    }
/// <summary>
/// 为设备配置、运行状态与生命周期场景提供测试夹具或替身，帮助验证边界行为而不依赖真实设备。
/// </summary>

    private sealed class ThrowingRuleEngine : IRuleEngine
    {
        public void SetDataSnapshotGetter(Func<string, object?> getDataSnapshot) { }
        public Task<int?> GetReadTimeoutMsAsync(int deviceId, IReadOnlyCollection<int> dataPointIds) => Task.FromResult<int?>(null);
        public Task<RuleExecutionResult> ExecuteRulesAsync(CollectedData data, CancellationToken cancellationToken = default) =>
            Task.FromException<RuleExecutionResult>(new InvalidOperationException("rule store unavailable"));
        public Task<List<RuleExecutionResult>> ExecuteRulesBatchAsync(IEnumerable<CollectedData> dataList, CancellationToken cancellationToken = default) =>
            Task.FromException<List<RuleExecutionResult>>(new InvalidOperationException("rule store unavailable"));
        public Task LoadRulesCacheAsync() => Task.CompletedTask;
        public Task RefreshRulesCacheAsync() => Task.CompletedTask;
        public void InvalidateDataPointRulesCache(int dataPointId) { }
        public void InvalidateDeviceRulesCache(int deviceId) { }
    }
}
