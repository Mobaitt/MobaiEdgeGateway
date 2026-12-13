// 业务说明：验证发送通道停止请求共享同一清理任务，超时隔离时仍保留 Worker 的网络资源和并发许可。
using EdgeGateway.Application.Abstractions.Sending;
using EdgeGateway.Application.Sending;
using EdgeGateway.Application.Sending.Models;
using EdgeGateway.Domain.Channels;
using EdgeGateway.Application.Collection.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EdgeGateway.Tests.Unit;

public sealed class ChannelSendRuntimeLifecycleTests
{
    [Fact]
    public async Task ConcurrentStopRequestsQuarantineOnceAndReleaseStrategyAfterWorkerExits()
    {
        var strategy = new BlockingSendStrategy();
        using var limiter = new SemaphoreSlim(1, 1);
        var runtime = CreateRuntime(strategy, limiter, sendTimeoutMs: 100, permitWaitTimeoutMs: 100);
        Assert.True(runtime.TryEnqueue(CreatePackage(), out _, out _));
        await strategy.SendStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var stopAttempts = Enumerable.Range(0, 100)
            .Select(_ => Assert.ThrowsAsync<TimeoutException>(() => runtime.StopAsync(TimeSpan.FromMilliseconds(50))))
            .ToArray();
        await Task.WhenAll(stopAttempts);

        Assert.Equal(0, strategy.DisposeCount);
        Assert.Equal(0, limiter.CurrentCount);

        strategy.ReleaseSend.TrySetResult();
        await runtime.StopAsync(TimeSpan.FromSeconds(2));
        await runtime.StopAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(1, strategy.DisposeCount);
        Assert.Equal(1, limiter.CurrentCount);
    }

    [Fact]
    public async Task PermitWaitIsBoundedAndDoesNotReleaseAnUnacquiredPermit()
    {
        var strategy = new BlockingSendStrategy();
        using var limiter = new SemaphoreSlim(0, 1);
        var runtime = CreateRuntime(strategy, limiter, sendTimeoutMs: 100, permitWaitTimeoutMs: 100);
        Assert.True(runtime.TryEnqueue(CreatePackage(), out _, out _));

        await runtime.StopAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(0, strategy.SendCount);
        Assert.Equal(1, strategy.DisposeCount);
        Assert.Equal(0, limiter.CurrentCount);
    }

    [Fact]
    public async Task DriverIgnoringCancellationKeepsPermitUntilItsActualTaskExits()
    {
        var strategy = new BlockingSendStrategy();
        using var limiter = new SemaphoreSlim(1, 1);
        var runtime = CreateRuntime(strategy, limiter, sendTimeoutMs: 100, driverExitGraceMs: 50);
        Assert.True(runtime.TryEnqueue(CreatePackage(), out _, out _));
        await strategy.SendStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await Assert.ThrowsAsync<TimeoutException>(() => runtime.StopAsync(TimeSpan.FromMilliseconds(500)));

        Assert.Equal(0, limiter.CurrentCount);
        Assert.Equal(0, strategy.DisposeCount);

        strategy.ReleaseSend.TrySetResult();
        await runtime.StopAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(1, limiter.CurrentCount);
        Assert.Equal(1, strategy.DisposeCount);
    }

    [Fact]
    public async Task StrategyCleanupFailureIsSharedAndIsNotRetried()
    {
        var strategy = new FailingDisposeStrategy();
        using var limiter = new SemaphoreSlim(1, 1);
        var runtime = new ChannelSendRuntime(1, "test", strategy, NullLogger.Instance, 0, 1000, limiter, TimeProvider.System);

        var first = await runtime.StopAsync(TimeSpan.FromSeconds(2));
        var second = await runtime.StopAsync(TimeSpan.FromSeconds(2));

        Assert.Same(first, second);
        Assert.True(first.WorkerCompleted);
        Assert.False(first.ResourcesReleased);
        Assert.False(first.CanRestart);
        Assert.IsType<InvalidOperationException>(first.CleanupError);
        Assert.Equal(1, strategy.DisposeCount);
    }

    [Fact]
    public async Task UnexpectedWorkerFailureReleasesPermitAndRestartsTheSendLoop()
    {
        var timeProvider = new FailOnceTimeProvider();
        var strategy = new RecoverySendStrategy();
        using var limiter = new SemaphoreSlim(1, 1);
        var runtime = new ChannelSendRuntime(
            1, "test", strategy, NullLogger.Instance, 0, 2000, limiter, timeProvider,
            permitWaitTimeoutMs: 1000);

        Assert.True(runtime.TryEnqueue(CreatePackage(), out _, out _));
        await timeProvider.FaultInjected.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(runtime.TryEnqueue(CreatePackage(), out _, out _));

        await strategy.SendStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(1, runtime.WorkerRestartCount);
        Assert.True(runtime.IsWorkerHealthy);
        Assert.Equal(1, limiter.CurrentCount);
        await runtime.StopAsync(TimeSpan.FromSeconds(2));
    }

    private static ChannelSendRuntime CreateRuntime(
        BlockingSendStrategy strategy,
        SemaphoreSlim limiter,
        int sendTimeoutMs,
        int driverExitGraceMs = 2000,
        int permitWaitTimeoutMs = 5000) =>
        new(1, "test", strategy, NullLogger.Instance, 0, sendTimeoutMs, limiter, TimeProvider.System,
            driverExitGraceMs: driverExitGraceMs, permitWaitTimeoutMs: permitWaitTimeoutMs);

    private static SendPackage CreatePackage() => new()
    {
        ChannelVersion = string.Empty,
        ChannelGeneration = 1,
        Channel = new Channel { Id = 1, Name = "test", Protocol = SendProtocol.Mqtt },
        DataList = [new CollectedData { DataPointId = 1, DeviceId = 1, Tag = "test", Value = 1 }]
    };

    private sealed class BlockingSendStrategy : ISendStrategy
    {
        private int _sendCount;
        private int _disposeCount;
        public TaskCompletionSource SendStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSend { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int SendCount => Volatile.Read(ref _sendCount);
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public string ProtocolName => "test";
        public Task InitializeAsync(Channel channel, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async Task<SendResult> SendAsync(SendPackage package, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _sendCount);
            SendStarted.TrySetResult();
            await ReleaseSend.Task;
            return SendResult.Success(1);
        }

        public Task DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            return Task.CompletedTask;
        }
    }

    private sealed class FailingDisposeStrategy : ISendStrategy
    {
        private int _disposeCount;
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public string ProtocolName => "test";
        public Task InitializeAsync(Channel channel, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<SendResult> SendAsync(SendPackage package, CancellationToken cancellationToken = default) =>
            Task.FromResult(SendResult.Success(1));
        public Task DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            return Task.FromException(new InvalidOperationException("测试策略清理失败"));
        }
    }

    private sealed class RecoverySendStrategy : ISendStrategy
    {
        public TaskCompletionSource SendStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ProtocolName => "test";
        public Task InitializeAsync(Channel channel, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<SendResult> SendAsync(SendPackage package, CancellationToken cancellationToken = default)
        {
            SendStarted.TrySetResult();
            return Task.FromResult(SendResult.Success(package.DataList.Count()));
        }

        public Task DisposeAsync() => Task.CompletedTask;
    }

    private sealed class FailOnceTimeProvider : TimeProvider
    {
        private int _shouldFail = 1;
        public TaskCompletionSource FaultInjected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override DateTimeOffset GetUtcNow()
        {
            if (Interlocked.Exchange(ref _shouldFail, 0) == 1)
            {
                FaultInjected.TrySetResult();
                throw new InvalidOperationException("注入一次发送循环时间源故障");
            }

            return base.GetUtcNow();
        }
    }
}
