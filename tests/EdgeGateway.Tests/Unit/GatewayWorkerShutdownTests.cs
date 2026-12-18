// 业务说明：验证网关关停阶段遵守同一个总时限，阶段超时后不按后续阶段数量继续累加等待。
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Common.Concurrency;
using EdgeGateway.Application.Configuration;
using EdgeGateway.Application.Devices.Runtime;
using EdgeGateway.Application.Sending;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Runtime.Collection;
using EdgeGateway.Host.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace EdgeGateway.Tests.Unit;

/// <summary>验证宿主关停共享预算和外层调用者取消隔离。</summary>
public sealed class GatewayWorkerShutdownTests
{
    /// <summary>关闭阶段只能使用同一个总预算，不能因为阶段切换重新获得等待时间。</summary>
    [Fact]
    public async Task ShutdownUsesOneBudgetAcrossAllPhases()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var collection = new BlockingShutdownCollectionRuntime(context.Collection);
        var worker = new GatewayWorker(
            collection,
            context.Sender,
            context.Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new GatewayOptions { Shutdown = new ShutdownOptions { TotalTimeoutSeconds = 1 } }),
            NullLogger<GatewayWorker>.Instance);
        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();

        var stopping = worker.StopAsync(CancellationToken.None);
        try
        {
            await stopping.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.InRange(System.Diagnostics.Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds, 850, 1600);
            Assert.True(collection.BlockedPhaseStarted);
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
            context.Services.GetRequiredService<IServiceScopeFactory>(),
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
        public Task OverrideDataPointValueAsync(DataPoint dataPoint, CollectedData sample, string deviceCode, IDisposable? controlOperation = null) =>
            inner.OverrideDataPointValueAsync(dataPoint, sample, deviceCode, controlOperation);
        public IDisposable BeginControlOperation(int deviceId) => inner.BeginControlOperation(deviceId);
        public ValueTask<IDisposable> AcquireControlOperationAsync(int deviceId, CancellationToken cancellationToken = default) =>
            inner.AcquireControlOperationAsync(deviceId, cancellationToken);
        public ValueTask<IDisposable> BeginDeviceMutationAsync(int deviceId, CancellationToken cancellationToken = default) =>
            inner.BeginDeviceMutationAsync(deviceId, cancellationToken);
        public Task StartAllAsync(CancellationToken cancellationToken) => inner.StartAllAsync(cancellationToken);
        public void BeginShutdown() => inner.BeginShutdown();
        public Task StopDeviceAsync(int deviceId, CancellationToken cancellationToken = default, IDisposable? mutationOperation = null) =>
            inner.StopDeviceAsync(deviceId, cancellationToken, mutationOperation);

        public Task StopAllAsync(
            CancellationToken cancellationToken = default,
            bool preserveSnapshotsForShutdown = false,
            ShutdownDeadline? shutdownDeadline = null)
        {
            DeviceStopStarted = true;
            return inner.StopAllAsync(cancellationToken, preserveSnapshotsForShutdown, shutdownDeadline);
        }

        public Task ReloadDeviceAsync(int deviceId, CancellationToken cancellationToken, IDisposable? mutationOperation = null) =>
            inner.ReloadDeviceAsync(deviceId, cancellationToken, mutationOperation);
        public Task RefreshDeviceDataPointsAsync(int deviceId, CancellationToken cancellationToken = default, IDisposable? mutationOperation = null) =>
            inner.RefreshDeviceDataPointsAsync(deviceId, cancellationToken, mutationOperation);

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

        public Task StartDeviceTaskByIdAsync(int deviceId, CancellationToken cancellationToken = default, IDisposable? mutationOperation = null) =>
            inner.StartDeviceTaskByIdAsync(deviceId, cancellationToken, mutationOperation);
    }
}
