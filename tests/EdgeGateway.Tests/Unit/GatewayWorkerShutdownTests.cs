// 业务说明：验证网关关停阶段遵守同一个总时限，阶段超时后不按后续阶段数量继续累加等待。
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Configuration;
using EdgeGateway.Application.Devices.Runtime;
using EdgeGateway.Application.Sending;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Runtime.Collection;
using EdgeGateway.Host.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace EdgeGateway.Tests.Unit;

/// <summary>验证宿主关停共享预算和外层调用者取消隔离。</summary>
public sealed class GatewayWorkerShutdownTests
{
    /// <summary>第一个阶段耗尽全局预算后，其余阶段应快速跳过而不是重新开始计时。</summary>
    [Fact]
    public async Task ShutdownUsesOneBudgetAcrossAllPhases()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var collection = new BlockingShutdownCollectionRuntime(context.Collection);
        var worker = new GatewayWorker(
            collection,
            context.Sender,
            Options.Create(new GatewayOptions { Shutdown = new ShutdownOptions { TotalTimeoutSeconds = 1 } }),
            NullLogger<GatewayWorker>.Instance);
        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();

        var stopping = worker.StopAsync(CancellationToken.None);
        try
        {
            await stopping.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.InRange(System.Diagnostics.Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds, 850, 1600);
            Assert.True(collection.BlockedPhaseStarted);
            Assert.False(collection.DeviceStopStarted);
        }
        finally
        {
            collection.ReleaseBlockedPhase.TrySetResult();
            await stopping;
        }
    }

    /// <summary>一个停止调用者取消自己的等待后，其他调用者仍应等待共享清理结果。</summary>
    [Fact]
    public async Task CancellingOneStopWaiterDoesNotCancelSharedShutdown()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var collection = new BlockingShutdownCollectionRuntime(context.Collection);
        var worker = new GatewayWorker(
            collection,
            context.Sender,
            Options.Create(new GatewayOptions { Shutdown = new ShutdownOptions { TotalTimeoutSeconds = 5 } }),
            NullLogger<GatewayWorker>.Instance);
        using var firstWaiterCancellation = new CancellationTokenSource();

        var firstWaiter = worker.StopAsync(firstWaiterCancellation.Token);
        try
        {
            await collection.BlockedPhaseEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            firstWaiterCancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await firstWaiter.WaitAsync(TimeSpan.FromSeconds(2)));

            collection.ReleaseBlockedPhase.TrySetResult();
            await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));

            Assert.True(collection.DeviceStopStarted);
        }
        finally
        {
            collection.ReleaseBlockedPhase.TrySetResult();
            try { await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (TimeoutException) { }
        }
    }

    /// <summary>仅阻塞周期触发器停止，其他设备采集调用转发到测试网关运行时。</summary>
    private sealed class BlockingShutdownCollectionRuntime(IDataCollectionRuntime inner) : IDataCollectionRuntime
    {
        public TaskCompletionSource ReleaseBlockedPhase { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource BlockedPhaseEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool BlockedPhaseStarted { get; private set; }
        public bool DeviceStopStarted { get; private set; }
        public RuntimeDeviceSnapshot GetDeviceRuntimeStatus(int deviceId) => inner.GetDeviceRuntimeStatus(deviceId);
        public Dictionary<int, RuntimeDeviceSnapshot> GetAllDeviceRuntimeStatuses() => inner.GetAllDeviceRuntimeStatuses();
        public bool IsDeviceCollecting(int deviceId) => inner.IsDeviceCollecting(deviceId);
        public Task StartAggregatorAsync(CancellationToken cancellationToken) => inner.StartAggregatorAsync(cancellationToken);
        public List<CollectedData> GetDeviceSnapshotData(int deviceId) => inner.GetDeviceSnapshotData(deviceId);
        public List<CollectedData> GetDeviceRealtimeData(int deviceId) => inner.GetDeviceRealtimeData(deviceId);
        public Task OverrideDataPointValueAsync(DataPoint dataPoint, object? value, string deviceCode, DataQuality? quality = null, IDisposable? controlOperation = null) =>
            inner.OverrideDataPointValueAsync(dataPoint, value, deviceCode, quality, controlOperation);
        public IDisposable BeginControlOperation(int deviceId) => inner.BeginControlOperation(deviceId);
        public Task StartAllAsync(CancellationToken cancellationToken) => inner.StartAllAsync(cancellationToken);
        public void BeginShutdown() => inner.BeginShutdown();
        public Task StopDeviceAsync(int deviceId, CancellationToken cancellationToken = default) => inner.StopDeviceAsync(deviceId, cancellationToken);

        public Task StopAllAsync(CancellationToken cancellationToken = default, bool preserveSnapshotsForShutdown = false)
        {
            DeviceStopStarted = true;
            return inner.StopAllAsync(cancellationToken, preserveSnapshotsForShutdown);
        }

        public Task ReloadDeviceAsync(int deviceId, CancellationToken cancellationToken) => inner.ReloadDeviceAsync(deviceId, cancellationToken);
        public Task RefreshDeviceDataPointsAsync(int deviceId, CancellationToken cancellationToken = default) => inner.RefreshDeviceDataPointsAsync(deviceId, cancellationToken);

        public async Task StopAggregatorAsync(bool flushFinalSnapshot = false, CancellationToken cancellationToken = default)
        {
            if (!flushFinalSnapshot && !BlockedPhaseStarted)
            {
                BlockedPhaseStarted = true;
                BlockedPhaseEntered.TrySetResult();
                await ReleaseBlockedPhase.Task;
                return;
            }
            await inner.StopAggregatorAsync(flushFinalSnapshot, cancellationToken);
        }

        public Task StartDeviceTaskByIdAsync(int deviceId, CancellationToken cancellationToken = default) => inner.StartDeviceTaskByIdAsync(deviceId, cancellationToken);
    }
}
