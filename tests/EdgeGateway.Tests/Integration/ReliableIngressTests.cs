// 业务说明：验证可靠遥测快照直接进入 SQLite 通道入口，不经过可覆盖的 LatestOnly 内存队列，并检查停机排空边界。
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Abstractions.Sending;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Sending.Models;
using EdgeGateway.Domain.Channels;
using EdgeGateway.Domain.DataPoints;
using Microsoft.Extensions.DependencyInjection;
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using Microsoft.Data.Sqlite;
using EdgeGateway.Infrastructure.Communication;
using Xunit;

namespace EdgeGateway.Tests.Integration;

/// <summary>验证可靠遥测在通道入口和发送服务停机期间的接受语义。</summary>
public sealed class ReliableIngressTests
{
    [Fact]
    public async Task OfflineMqttBroker_DoesNotBlockReliableIngressReadiness()
    {
        var store = new InMemoryReliableStore();
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton<IReliableMessageStore>(store));
        var point = await context.AddPointAsync();
        var channel = new Channel
        {
            Code = "offline-mqtt-ingress",
            Name = "离线 MQTT 可靠通道",
            Protocol = SendProtocol.Mqtt,
            Endpoint = "mqtt://127.0.0.1:1",
            MqttTopic = "gateway/offline",
            MqttQos = 1,
            IsEnabled = true,
            EnableOfflineStorage = true
        };
        context.Db.Channels.Add(channel);
        await context.Db.SaveChangesAsync();
        context.Db.ChannelDataPointMappings.Add(new ChannelDataPointMapping
        {
            ChannelId = channel.Id,
            DataPointId = point.Id,
            IsEnabled = true
        });
        await context.Db.SaveChangesAsync();

        // 本地配置与队列代际正常时，Broker 离线不应阻止入口就绪和 SQLite 提交。
        await context.Sender.InitializeChannelsAsync();
        var result = Assert.Single(await context.Sender.DispatchWithResultAsync([new CollectedData
        {
            DataPointId = point.Id,
            DeviceId = point.DeviceId,
            Tag = point.Tag,
            DataPointName = point.Name,
            Value = 31,
            Quality = DataQuality.Good,
            Timestamp = DateTime.UtcNow
        }]));

        Assert.Equal(IngressStatus.Accepted, result.Status);
        Assert.True(context.Sender.IsChannelRuntimeRunning(channel.Id));
        Assert.Single(store.Messages);
    }

    /// <summary>验证 Broker 冷启动离线时，1000 个可靠快照都只在实际 SQLite 提交后报告已接受。</summary>
    [Fact]
    public async Task OfflineMqttBroker_PersistsOneThousandAcceptedSnapshotsToSqlite()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"gateway-queue-capacity-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var store = new SqliteReliableMessageStore(Path.Combine(directory, "message-queue.db"), minimumFreeSpaceBytes: 0);
        var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton<IReliableMessageStore>(store));
        try
        {
            await store.InitializeAsync();
            var point = await context.AddPointAsync();
            var channel = new Channel
            {
                Code = "offline-mqtt-sqlite-capacity",
                Name = "离线 MQTT SQLite 容量验证",
                Protocol = SendProtocol.Mqtt,
                Endpoint = "mqtt://127.0.0.1:1",
                MqttTopic = "gateway/offline",
                MqttQos = 1,
                IsEnabled = true,
                EnableOfflineStorage = true,
                MaxRetries = 100
            };
            context.Db.Channels.Add(channel);
            await context.Db.SaveChangesAsync();
            context.Db.ChannelDataPointMappings.Add(new ChannelDataPointMapping
            {
                ChannelId = channel.Id,
                DataPointId = point.Id,
                IsEnabled = true
            });
            await context.Db.SaveChangesAsync();
            await context.Sender.InitializeChannelsAsync();

            var accepted = 0;
            for (var index = 0; index < 1000; index++)
            {
                var result = Assert.Single(await context.Sender.DispatchWithResultAsync([new CollectedData
                {
                    DataPointId = point.Id,
                    DeviceId = point.DeviceId,
                    Tag = point.Tag,
                    DataPointName = point.Name,
                    Value = index,
                    Quality = DataQuality.Good,
                    Timestamp = DateTime.UtcNow
                }]));
                Assert.Equal(IngressStatus.Accepted, result.Status);
                accepted++;
            }

            var statistics = await store.GetStatisticsAsync();
            Assert.Equal(1000, accepted);
            Assert.Equal(1000, statistics.PendingCount + statistics.SendingCount + statistics.RetryCount + statistics.DeadLetterCount);
        }
        finally
        {
            await context.DisposeAsync();
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task PartialChannelRejectionDoesNotRetryAlreadyAcceptedChannel()
    {
        var store = new ChannelSelectiveFailureStore();
        var strategy = new CountingSendStrategy();
        await using var context = await GatewayTestContext.CreateAsync(services =>
        {
            services.AddSingleton<IReliableMessageStore>(store);
            services.AddSingleton(strategy);
        });
        var point = await context.AddPointAsync();
        context.Services.GetRequiredService<SendStrategyRegistry>()
            .Register<CountingSendStrategy>(SendProtocol.Mqtt)
            .Register<CountingSendStrategy>(SendProtocol.LocalFile);

        var reliable = new Channel
        {
            Code = "partial-reliable",
            Name = "Partial reliable",
            Protocol = SendProtocol.Mqtt,
            IsEnabled = true,
            EnableOfflineStorage = true,
            MqttQos = 1
        };
        var latest = new Channel
        {
            Code = "partial-latest",
            Name = "Partial latest",
            Protocol = SendProtocol.LocalFile,
            Endpoint = "unused",
            IsEnabled = true
        };
        context.Db.Channels.AddRange(reliable, latest);
        await context.Db.SaveChangesAsync();
        store.RejectedChannelId = reliable.Id;
        context.Db.ChannelDataPointMappings.AddRange(
            new ChannelDataPointMapping { ChannelId = reliable.Id, DataPointId = point.Id, IsEnabled = true },
            new ChannelDataPointMapping { ChannelId = latest.Id, DataPointId = point.Id, IsEnabled = true });
        await context.Db.SaveChangesAsync();
        await context.Sender.InitializeChannelsAsync();

        var results = await context.Sender.DispatchWithResultAsync([new CollectedData
        {
            DataPointId = point.Id,
            DeviceId = point.DeviceId,
            Tag = point.Tag,
            DataPointName = point.Name,
            Value = 31,
            Quality = DataQuality.Good,
            Timestamp = DateTime.UtcNow
        }]);

        Assert.Equal(IngressStatus.Rejected, Assert.Single(results, result => result.ChannelId == reliable.Id).Status);
        Assert.Equal(IngressStatus.Accepted, Assert.Single(results, result => result.ChannelId == latest.Id).Status);
        await strategy.Sent.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, strategy.SendCount);
        Assert.Empty(store.Messages);
    }

    [Fact]
    public async Task DisposeDefersQueueCheckpointWhileAChannelStillOwnsTheStore()
    {
        var store = new TrackingReliableStore();
        var strategy = new FailingDisposeStrategy();
        var context = await GatewayTestContext.CreateAsync(services =>
        {
            services.AddSingleton<IReliableMessageStore>(store);
            services.AddSingleton(strategy);
        });
        try
        {
            var point = await context.AddPointAsync();
            context.Services.GetRequiredService<SendStrategyRegistry>().Register<FailingDisposeStrategy>(SendProtocol.Mqtt);
            context.Db.Channels.Add(new Channel
            {
                Code = "store-owner",
                Name = "Store owner",
                Protocol = SendProtocol.Mqtt,
                IsEnabled = true,
                EnableOfflineStorage = true,
                MqttQos = 1
            });
            await context.Db.SaveChangesAsync();
            context.Db.ChannelDataPointMappings.Add(new ChannelDataPointMapping
            {
                ChannelId = context.Db.Channels.Local.Single().Id,
                DataPointId = point.Id,
                IsEnabled = true
            });
            await context.Db.SaveChangesAsync();
            await context.Sender.InitializeChannelsAsync();
            var cleanupCountAfterInitialization = store.CleanupCount;

            await Assert.ThrowsAsync<AggregateException>(() => context.Sender.DisposeAllAsync());

            var channelId = context.Db.Channels.Local.Single().Id;
            Assert.Equal(1, context.Sender.ActiveChannelRuntimeCount);
            Assert.False(context.Sender.GetChannelRuntimeStatus(channelId).ResourcesReleased);
            Assert.Equal(cleanupCountAfterInitialization, store.CleanupCount);
            Assert.Equal(0, store.CheckpointCount);
        }
        finally
        {
            try { await context.DisposeAsync(); }
            catch (AggregateException) { /* The test intentionally keeps a failed strategy registered and verifies safe deferral. */ }
        }
    }

    [Fact]
    public async Task ReliableSnapshotsDoNotDisappearWhenManyArriveBeforeWorkerRuns()
    {
        var store = new InMemoryReliableStore();
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton<IReliableMessageStore>(store));
        var point = await context.AddPointAsync();
        var channel = new Channel
        {
            Code = "reliable-ingress",
            Name = "Reliable ingress",
            Protocol = SendProtocol.LocalFile,
            Endpoint = Path.Combine(Path.GetTempPath(), $"gateway-{Guid.NewGuid():N}.jsonl"),
            IsEnabled = true,
            EnableOfflineStorage = true
        };
        context.Db.Channels.Add(channel);
        await context.Db.SaveChangesAsync();
        context.Db.ChannelDataPointMappings.Add(new ChannelDataPointMapping
        {
            ChannelId = channel.Id,
            DataPointId = point.Id,
            IsEnabled = true
        });
        await context.Db.SaveChangesAsync();
        await context.Sender.InitializeChannelsAsync();

        var results = await Task.WhenAll(Enumerable.Range(0, 100).Select(value =>
            context.Sender.DispatchWithResultAsync([new CollectedData
            {
                DataPointId = point.Id,
                DeviceId = point.DeviceId,
                Tag = point.Tag,
                DataPointName = point.Name,
                Value = value,
                Quality = DataQuality.Good,
                Timestamp = DateTime.UtcNow
            }])));

        Assert.All(results.SelectMany(result => result), result => Assert.Equal(IngressStatus.Accepted, result.Status));
        Assert.Equal(100, store.Messages.Count);
        Assert.Equal(100, store.Messages.Select(message => message.MessageId).Distinct().Count());
    }

    [Fact]
    public async Task AToBToARouteChangeDoesNotRebindAnAlreadyCapturedSnapshot()
    {
        var store = new InMemoryReliableStore();
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton<IReliableMessageStore>(store));
        var point = await context.AddPointAsync();
        var channel = new Channel
        {
            Code = "aba-reliable-route",
            Name = "ABA reliable route",
            Protocol = SendProtocol.LocalFile,
            Endpoint = "destination-a",
            IsEnabled = true,
            EnableOfflineStorage = true
        };
        context.Db.Channels.Add(channel);
        await context.Db.SaveChangesAsync();
        context.Db.ChannelDataPointMappings.Add(new ChannelDataPointMapping
        {
            ChannelId = channel.Id,
            DataPointId = point.Id,
            IsEnabled = true
        });
        await context.Db.SaveChangesAsync();
        await context.Sender.InitializeChannelsAsync();

        var snapshot = new CollectedData
        {
            DataPointId = point.Id,
            DeviceId = point.DeviceId,
            Tag = point.Tag,
            DataPointName = point.Name,
            Value = 42,
            Quality = DataQuality.Good,
            Timestamp = DateTime.UtcNow
        };
        using var releaseEnumeration = new ManualResetEventSlim();
        var gatedInput = new GatedCollectedDataEnumerable(snapshot, releaseEnumeration);
        var dispatch = Task.Run(() => context.Sender.DispatchWithResultAsync(gatedInput));
        try
        {
            await gatedInput.EnumerationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            channel.Endpoint = "destination-b";
            await context.Db.SaveChangesAsync();
            await context.Sender.RefreshChannelsCacheForceAsync();

            channel.Endpoint = "destination-a";
            await context.Db.SaveChangesAsync();
            await context.Sender.RefreshChannelsCacheForceAsync();
        }
        finally
        {
            releaseEnumeration.Set();
        }

        var result = Assert.Single(await dispatch.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(IngressStatus.Rejected, result.Status);
        Assert.Contains("代际", result.Reason, StringComparison.Ordinal);
        Assert.Empty(store.Messages);
    }

    [Fact]
    public async Task DisposeWaitsForAcceptedReliableIngressAndRejectsLaterSnapshots()
    {
        var store = new InMemoryReliableStore(blockEnqueue: true);
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton<IReliableMessageStore>(store));
        var point = await context.AddPointAsync();
        var channel = new Channel
        {
            Code = "reliable-drain",
            Name = "Reliable drain",
            Protocol = SendProtocol.LocalFile,
            Endpoint = Path.Combine(Path.GetTempPath(), $"gateway-{Guid.NewGuid():N}.jsonl"),
            IsEnabled = true,
            EnableOfflineStorage = true
        };
        context.Db.Channels.Add(channel);
        await context.Db.SaveChangesAsync();
        context.Db.ChannelDataPointMappings.Add(new ChannelDataPointMapping
        {
            ChannelId = channel.Id,
            DataPointId = point.Id,
            IsEnabled = true
        });
        await context.Db.SaveChangesAsync();
        await context.Sender.InitializeChannelsAsync();

        var dispatch = context.Sender.DispatchWithResultAsync([new CollectedData
        {
            DataPointId = point.Id,
            DeviceId = point.DeviceId,
            Tag = point.Tag,
            Value = 7,
            Quality = DataQuality.Good,
            Timestamp = DateTime.UtcNow
        }]);
        await store.EnqueueStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var disposal = context.Sender.DisposeAllAsync();
        Assert.False(disposal.IsCompleted);

        store.ReleaseEnqueue.TrySetResult();
        var accepted = await dispatch.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(IngressStatus.Accepted, Assert.Single(accepted).Status);
        await disposal.WaitAsync(TimeSpan.FromSeconds(5));

        var afterStop = await context.Sender.DispatchWithResultAsync([]);
        Assert.Equal(IngressStatus.NotRunning, Assert.Single(afterStop).Status);
    }

    [Fact]
    public async Task PersistenceFailureIsReportedAsRejectedInsteadOfSilentAcceptance()
    {
        var store = new InMemoryReliableStore(failEnqueue: true);
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton<IReliableMessageStore>(store));
        var point = await context.AddPointAsync();
        var channel = new Channel
        {
            Code = "reliable-persistence-failure",
            Name = "Reliable persistence failure",
            Protocol = SendProtocol.LocalFile,
            Endpoint = Path.Combine(Path.GetTempPath(), $"gateway-{Guid.NewGuid():N}.jsonl"),
            IsEnabled = true,
            EnableOfflineStorage = true
        };
        context.Db.Channels.Add(channel);
        await context.Db.SaveChangesAsync();
        context.Db.ChannelDataPointMappings.Add(new ChannelDataPointMapping
        {
            ChannelId = channel.Id,
            DataPointId = point.Id,
            IsEnabled = true
        });
        await context.Db.SaveChangesAsync();
        await context.Sender.InitializeChannelsAsync();

        var snapshot = new CollectedData
        {
            DataPointId = point.Id,
            DeviceId = point.DeviceId,
            Tag = point.Tag,
            Value = 9,
            Quality = DataQuality.Good,
            Timestamp = DateTime.UtcNow
        };
        var result = Assert.Single(await context.Sender.DispatchWithResultAsync([snapshot]));

        Assert.Equal(IngressStatus.Rejected, result.Status);
        Assert.Contains("可靠消息持久化失败", result.Reason);
        Assert.Empty(store.Messages);
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.Sender.DispatchAsync([snapshot]));
    }

    [Fact]
    public async Task ConcurrentDisposeCallsShareOneCompletedShutdown()
    {
        await using var context = await GatewayTestContext.CreateAsync();

        await Task.WhenAll(
            context.Sender.DisposeAllAsync(),
            context.Sender.DisposeAllAsync(),
            context.Sender.DisposeAllAsync());

        var result = await context.Sender.DispatchWithResultAsync([]);
        Assert.Equal(IngressStatus.NotRunning, Assert.Single(result).Status);
    }

    /// <summary>为可靠入口测试保留已接受消息并提供可控的 SQLite 提交屏障。</summary>
    private sealed class InMemoryReliableStore(bool blockEnqueue = false, bool failEnqueue = false) : IReliableMessageStore
    {
        private readonly List<ReliableQueueMessage> _messages = [];
        private readonly Dictionary<int, (string Version, long Generation)> _activeGenerations = [];
        private readonly object _sync = new();
        public IReadOnlyList<ReliableQueueMessage> Messages { get { lock (_sync) return _messages.ToArray(); } }
        public TaskCompletionSource EnqueueStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseEnqueue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<long> ActivateChannelGenerationAsync(int channelId, string channelVersion, CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                if (!_activeGenerations.TryGetValue(channelId, out var active))
                    active = (channelVersion, 1);
                else if (!string.Equals(active.Version, channelVersion, StringComparison.Ordinal))
                    active = (channelVersion, checked(active.Generation + 1));
                _activeGenerations[channelId] = active;
                return Task.FromResult(active.Generation);
            }
        }

        public async Task<bool> EnqueueAsync(ReliableQueueMessage message, long maxStorageBytes, TimeSpan terminalRetention, CancellationToken cancellationToken = default)
        {
            EnqueueStarted.TrySetResult();
            if (blockEnqueue)
                await ReleaseEnqueue.Task.WaitAsync(cancellationToken);
            if (failEnqueue)
                throw new IOException("模拟可靠队列提交失败");
            lock (_sync) _messages.Add(message);
            return true;
        }

        public Task<ReliableQueueMessage?> ClaimNextAsync(int channelId, DateTimeOffset now, DateTimeOffset leaseUntil, int maxRetries, CancellationToken cancellationToken = default) => Task.FromResult<ReliableQueueMessage?>(null);
        public Task MarkAcknowledgedAsync(string messageId, DateTimeOffset acknowledgedAt, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MarkExpiredAsync(string messageId, string reason, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ScheduleRetryAsync(string messageId, int retryCount, int maxRetries, DateTimeOffset nextRetryAt, string error, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ExpireChannelAsync(int channelId, string reason, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CleanupAsync(DateTimeOffset now, TimeSpan terminalRetention, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ReliableQueueStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new ReliableQueueStatistics(_messages.Count, 0, 0, 0, 0));
        public Task CheckpointAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    /// <summary>在数据枚举开始处暂停派发，稳定复现缓存快照取得后发生的配置回滚时序。</summary>
    private sealed class GatedCollectedDataEnumerable(CollectedData data, ManualResetEventSlim release) : IEnumerable<CollectedData>
    {
        public TaskCompletionSource EnumerationStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IEnumerator<CollectedData> GetEnumerator() => Enumerate().GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        private IEnumerable<CollectedData> Enumerate()
        {
            EnumerationStarted.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("测试未及时释放路由快照枚举屏障。");
            yield return data;
        }
    }

    /// <summary>只拒绝指定通道的持久化请求，用于核实其余已接受路由不会被重复提交。</summary>
    private sealed class ChannelSelectiveFailureStore : IReliableMessageStore
    {
        public int RejectedChannelId { get; set; }
        public IReadOnlyList<ReliableQueueMessage> Messages { get; private set; } = [];
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> EnqueueAsync(ReliableQueueMessage message, long maxStorageBytes, TimeSpan terminalRetention, CancellationToken cancellationToken = default)
        {
            if (message.ChannelId == RejectedChannelId)
                throw new IOException("测试模拟该通道的 SQLite 持久化失败");
            Messages = Messages.Append(message).ToArray();
            return Task.FromResult(true);
        }
        public Task<ReliableQueueMessage?> ClaimNextAsync(int channelId, DateTimeOffset now, DateTimeOffset leaseUntil, int maxRetries, CancellationToken cancellationToken = default) => Task.FromResult<ReliableQueueMessage?>(null);
        public Task MarkAcknowledgedAsync(string messageId, DateTimeOffset acknowledgedAt, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MarkExpiredAsync(string messageId, string reason, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ScheduleRetryAsync(string messageId, int retryCount, int maxRetries, DateTimeOffset nextRetryAt, string error, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ExpireChannelAsync(int channelId, string reason, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CleanupAsync(DateTimeOffset now, TimeSpan terminalRetention, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ReliableQueueStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new ReliableQueueStatistics(Messages.Count, 0, 0, 0, 0));
        public Task CheckpointAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    /// <summary>记录非可靠通道的实际发送次数，确认部分拒绝不会触发已接受路由的隐式重放。</summary>
    private sealed class CountingSendStrategy : ISendStrategy
    {
        private int _sendCount;
        public int SendCount => Volatile.Read(ref _sendCount);
        public TaskCompletionSource Sent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ProtocolName => "IngressTest";
        public Task InitializeAsync(Channel channel, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<SendResult> SendAsync(SendPackage package, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _sendCount);
            Sent.TrySetResult();
            return Task.FromResult(SendResult.Success(package.DataList.Count()));
        }
        public Task DisposeAsync() => Task.CompletedTask;
    }

    /// <summary>记录存储维护调用，确保仍被发送运行时占用时跳过清理与 checkpoint。</summary>
    private sealed class TrackingReliableStore : IReliableMessageStore
    {
        private int _cleanupCount;
        private int _checkpointCount;
        public int CleanupCount => Volatile.Read(ref _cleanupCount);
        public int CheckpointCount => Volatile.Read(ref _checkpointCount);
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> EnqueueAsync(ReliableQueueMessage message, long maxStorageBytes, TimeSpan terminalRetention, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<ReliableQueueMessage?> ClaimNextAsync(int channelId, DateTimeOffset now, DateTimeOffset leaseUntil, int maxRetries, CancellationToken cancellationToken = default) => Task.FromResult<ReliableQueueMessage?>(null);
        public Task MarkAcknowledgedAsync(string messageId, DateTimeOffset acknowledgedAt, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MarkExpiredAsync(string messageId, string reason, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ScheduleRetryAsync(string messageId, int retryCount, int maxRetries, DateTimeOffset nextRetryAt, string error, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ExpireChannelAsync(int channelId, string reason, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CleanupAsync(DateTimeOffset now, TimeSpan terminalRetention, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _cleanupCount);
            return Task.CompletedTask;
        }
        public Task<ReliableQueueStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new ReliableQueueStatistics(0, 0, 0, 0, 0));
        public Task CheckpointAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _checkpointCount);
            return Task.CompletedTask;
        }
    }

    /// <summary>模拟第三方策略清理失败，确认拥有存储的通道保持隔离而不被提前移除。</summary>
    private sealed class FailingDisposeStrategy : ISendStrategy
    {
        public string ProtocolName => "FailingDispose";
        public Task InitializeAsync(Channel channel, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<SendResult> SendAsync(SendPackage package, CancellationToken cancellationToken = default) => Task.FromResult(SendResult.Success(package.DataList.Count()));
        public Task DisposeAsync() => Task.FromException(new InvalidOperationException("测试模拟策略资源未能关闭"));
    }
}
