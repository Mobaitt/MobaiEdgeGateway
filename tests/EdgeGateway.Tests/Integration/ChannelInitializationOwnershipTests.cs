// 业务说明：验证发送通道初始化在策略、候选 Runtime 和注册表之间的资源所有权交接及失败清理。
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Abstractions.Sending;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Sending.Models;
using EdgeGateway.Domain.Channels;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Infrastructure.Communication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace EdgeGateway.Tests.Integration;

/// <summary>
/// 通过 SQLite 代际激活屏障验证初始化失败、关闭竞争时策略只由当前所有者释放。
/// </summary>
public sealed class ChannelInitializationOwnershipTests
{
    [Fact]
    public async Task GenerationActivationFailureDisposesStrategyExactlyOnce()
    {
        var strategy = new CountingStrategy();
        var store = new ControlledGenerationStore { FailActivation = true };
        await using var context = await CreateContextAsync(strategy, store);
        var channel = await AddChannelAsync(context);
        context.Services.GetRequiredService<SendStrategyRegistry>().Register<CountingStrategy>(SendProtocol.Mqtt);

        await Assert.ThrowsAsync<IOException>(() => context.Sender.EnableChannelAsync(channel.Id));

        Assert.Equal(1, strategy.DisposeCount);
        Assert.False(context.Sender.IsChannelRuntimeRunning(channel.Id));
    }

    [Fact]
    public async Task RepeatedInitializationFailureReturnsStrategyOwnershipToBaseline()
    {
        var tracker = new StrategyTracker();
        var store = new ControlledGenerationStore { FailActivation = true };
        await using var context = await GatewayTestContext.CreateAsync(services =>
        {
            services.RemoveAll<IReliableMessageStore>();
            services.AddSingleton<IReliableMessageStore>(store);
            services.AddSingleton(tracker);
            services.AddTransient<TrackedStrategy>(provider => new TrackedStrategy(provider.GetRequiredService<StrategyTracker>()));
        });
        var channel = await AddChannelAsync(context);
        context.Services.GetRequiredService<SendStrategyRegistry>().Register<TrackedStrategy>(SendProtocol.Mqtt);

        for (var attempt = 0; attempt < 1000; attempt++)
            await Assert.ThrowsAsync<IOException>(() => context.Sender.EnableChannelAsync(channel.Id));

        Assert.Equal(1000, tracker.CreatedCount);
        Assert.Equal(1000, tracker.DisposedCount);
        Assert.False(context.Sender.IsChannelRuntimeRunning(channel.Id));
    }

    [Fact]
    public async Task StrategyInitializationAndCleanupFailuresRemainObservableTogether()
    {
        var strategy = new FaultingStrategy();
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton(strategy));
        var channel = await AddChannelAsync(context);
        context.Services.GetRequiredService<SendStrategyRegistry>().Register<FaultingStrategy>(SendProtocol.Mqtt);

        var failure = await Assert.ThrowsAsync<AggregateException>(() => context.Sender.EnableChannelAsync(channel.Id));

        var errors = failure.Flatten().InnerExceptions;
        Assert.Contains(errors, exception => exception is IOException && exception.Message.Contains("初始化", StringComparison.Ordinal));
        Assert.Contains(errors, exception => exception is InvalidOperationException && exception.Message.Contains("释放", StringComparison.Ordinal));
        Assert.Equal(1, strategy.DisposeCount);
        Assert.False(context.Sender.IsChannelRuntimeRunning(channel.Id));
    }

    [Fact]
    public async Task ShutdownDuringGenerationActivationStopsUnregisteredCandidateRuntime()
    {
        var strategy = new CountingStrategy();
        var store = new ControlledGenerationStore { BlockActivation = true };
        await using var context = await CreateContextAsync(strategy, store);
        var channel = await AddChannelAsync(context);
        context.Services.GetRequiredService<SendStrategyRegistry>().Register<CountingStrategy>(SendProtocol.Mqtt);

        var initialization = context.Sender.EnableChannelAsync(channel.Id);
        await store.ActivationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var shutdown = context.Sender.DisposeAllAsync();
        Assert.Equal(IngressStatus.NotRunning,
            Assert.Single(await context.Sender.DispatchWithResultAsync([])).Status);

        store.ReleaseActivation.TrySetResult();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => initialization);
        await shutdown.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(1, strategy.DisposeCount);
        Assert.False(context.Sender.IsChannelRuntimeRunning(channel.Id));
    }

    [Fact]
    public async Task CancellationWhileWaitingForIngressLockDisposesCreatedStrategyExactlyOnce()
    {
        var tracker = new StrategyTracker();
        var store = new ControlledGenerationStore { BlockEnqueue = true };
        await using var context = await GatewayTestContext.CreateAsync(services =>
        {
            services.RemoveAll<IReliableMessageStore>();
            services.AddSingleton<IReliableMessageStore>(store);
            services.AddSingleton(tracker);
            services.AddTransient<TrackedStrategy>(provider => new TrackedStrategy(provider.GetRequiredService<StrategyTracker>()));
        });
        var channel = await AddChannelAsync(context, enableOfflineStorage: true);
        context.Services.GetRequiredService<SendStrategyRegistry>().Register<TrackedStrategy>(SendProtocol.Mqtt);
        await context.Sender.InitializeChannelsAsync();

        var point = context.Db.DataPoints.Single();
        var dispatch = context.Sender.DispatchWithResultAsync([new CollectedData
        {
            DataPointId = point.Id,
            DeviceId = point.DeviceId,
            Tag = point.Tag,
            DataPointName = point.Name,
            Value = 1,
            Quality = DataQuality.Good,
            Timestamp = DateTime.UtcNow
        }]);
        try
        {
            await store.EnqueueStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            using var cancellation = new CancellationTokenSource();
            var initialization = context.Sender.EnableChannelAsync(channel.Id, cancellation.Token);
            await tracker.SecondStrategyInitialized.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => initialization);
            Assert.Equal(2, tracker.CreatedCount);
            Assert.Equal(2, tracker.DisposedCount);
            Assert.False(context.Sender.IsChannelRuntimeRunning(channel.Id));
        }
        finally
        {
            store.ReleaseEnqueue.TrySetResult();
        }

        Assert.Equal(IngressStatus.Accepted, Assert.Single(await dispatch.WaitAsync(TimeSpan.FromSeconds(5))).Status);
    }

    private static async Task<GatewayTestContext> CreateContextAsync(CountingStrategy strategy, ControlledGenerationStore store) =>
        await GatewayTestContext.CreateAsync(services =>
        {
            services.RemoveAll<IReliableMessageStore>();
            services.AddSingleton<IReliableMessageStore>(store);
            services.AddSingleton(strategy);
        });

    private static async Task<Channel> AddChannelAsync(GatewayTestContext context, bool enableOfflineStorage = false)
    {
        var device = new Device { Code = "ownership-device", Name = "Ownership test", Protocol = CollectionProtocol.Simulator };
        var point = new DataPoint { Device = device, Name = "Value", Tag = "ownership.value", DataType = DataValueType.Int16 };
        var channel = new Channel
        {
            Code = "ownership-channel",
            Name = "Ownership test",
            Protocol = SendProtocol.Mqtt,
            IsEnabled = true,
            EnableOfflineStorage = enableOfflineStorage,
            MqttQos = enableOfflineStorage ? 1 : 0
        };
        context.Db.Channels.Add(channel);
        context.Db.ChannelDataPointMappings.Add(new ChannelDataPointMapping { Channel = channel, DataPoint = point, IsEnabled = true });
        await context.Db.SaveChangesAsync();
        return channel;
    }

    /// <summary>跟踪瞬态策略实例，验证初始化取消后新旧策略都由各自所有者恰好释放一次。</summary>
    private sealed class StrategyTracker
    {
        private int _createdCount;
        private int _initializedCount;
        private int _disposedCount;
        public int CreatedCount => Volatile.Read(ref _createdCount);
        public int DisposedCount => Volatile.Read(ref _disposedCount);
        public TaskCompletionSource SecondStrategyInitialized { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Created() => Interlocked.Increment(ref _createdCount);
        public void Initialized()
        {
            if (Interlocked.Increment(ref _initializedCount) == 2)
                SecondStrategyInitialized.TrySetResult();
        }
        public void Disposed() => Interlocked.Increment(ref _disposedCount);
    }

    /// <summary>由 DI 按通道初始化创建的瞬态假策略，只记录工厂与释放次数，不执行外部发送。</summary>
    private sealed class TrackedStrategy : ISendStrategy
    {
        private readonly StrategyTracker _tracker;
        private int _disposed;
        public string ProtocolName => "TrackedOwnershipTest";

        public TrackedStrategy(StrategyTracker tracker)
        {
            _tracker = tracker;
            tracker.Created();
        }

        public Task InitializeAsync(Channel channel, CancellationToken cancellationToken = default)
        {
            _tracker.Initialized();
            return Task.CompletedTask;
        }

        public Task<SendResult> SendAsync(SendPackage package, CancellationToken cancellationToken = default) =>
            Task.FromResult(SendResult.Success(package.DataList.Count()));

        public Task DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                _tracker.Disposed();
            return Task.CompletedTask;
        }
    }

    /// <summary>记录策略清理次数，用于检测初始化失败路径中的漏释放和双重释放。</summary>
    private sealed class CountingStrategy : ISendStrategy
    {
        private int _disposeCount;
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public string ProtocolName => "OwnershipTest";
        public Task InitializeAsync(Channel channel, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<SendResult> SendAsync(SendPackage package, CancellationToken cancellationToken = default) =>
            Task.FromResult(SendResult.Success(package.DataList.Count()));
        public Task DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            return Task.CompletedTask;
        }
    }

    /// <summary>同时注入策略初始化和释放故障，验证原始异常与清理异常都会保留给调用方。</summary>
    private sealed class FaultingStrategy : ISendStrategy
    {
        private int _disposeCount;
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public string ProtocolName => "FaultingOwnershipTest";
        public Task InitializeAsync(Channel channel, CancellationToken cancellationToken = default) =>
            Task.FromException(new IOException("模拟策略初始化失败"));
        public Task<SendResult> SendAsync(SendPackage package, CancellationToken cancellationToken = default) =>
            Task.FromResult(SendResult.Success(0));
        public Task DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            return Task.FromException(new InvalidOperationException("模拟策略资源释放失败"));
        }
    }

    /// <summary>在 SQLite 代际激活边界注入失败或屏障，模拟初始化交接期间的故障。</summary>
    private sealed class ControlledGenerationStore : IReliableMessageStore
    {
        public bool FailActivation { get; init; }
        public bool BlockActivation { get; init; }
        public bool BlockEnqueue { get; init; }
        public TaskCompletionSource ActivationStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseActivation { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource EnqueueStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseEnqueue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public async Task<bool> EnqueueAsync(ReliableQueueMessage message, long maxStorageBytes, TimeSpan terminalRetention, CancellationToken cancellationToken = default)
        {
            EnqueueStarted.TrySetResult();
            if (BlockEnqueue)
                await ReleaseEnqueue.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        public Task<ReliableQueueMessage?> ClaimNextAsync(int channelId, DateTimeOffset now, DateTimeOffset leaseUntil, int maxRetries, CancellationToken cancellationToken = default) => Task.FromResult<ReliableQueueMessage?>(null);
        public async Task<long> ActivateChannelGenerationAsync(int channelId, string channelVersion, CancellationToken cancellationToken = default)
        {
            ActivationStarted.TrySetResult();
            if (FailActivation)
                throw new IOException("模拟代际持久化失败");
            if (BlockActivation)
                await ReleaseActivation.Task.ConfigureAwait(false);
            return 1;
        }
        public Task MarkAcknowledgedAsync(string messageId, DateTimeOffset acknowledgedAt, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MarkExpiredAsync(string messageId, string reason, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ScheduleRetryAsync(string messageId, int retryCount, int maxRetries, DateTimeOffset nextRetryAt, string error, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ExpireChannelAsync(int channelId, string reason, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CleanupAsync(DateTimeOffset now, TimeSpan terminalRetention, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ReliableQueueStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new ReliableQueueStatistics(0, 0, 0, 0, 0));
        public Task CheckpointAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
