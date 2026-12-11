// 业务说明：验证可靠遥测快照直接进入 SQLite 通道入口，不经过可覆盖的 LatestOnly 内存队列，并检查停机排空边界。
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Sending.Models;
using EdgeGateway.Domain.Channels;
using EdgeGateway.Domain.DataPoints;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EdgeGateway.Tests.Integration;

/// <summary>验证可靠遥测在通道入口和发送服务停机期间的接受语义。</summary>
public sealed class ReliableIngressTests
{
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
        private readonly object _sync = new();
        public IReadOnlyList<ReliableQueueMessage> Messages { get { lock (_sync) return _messages.ToArray(); } }
        public TaskCompletionSource EnqueueStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseEnqueue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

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
}
