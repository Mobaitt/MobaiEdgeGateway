// 业务说明：验证通道配置热更新后，旧目标版本的可靠消息进入终态而不会发送到新目标。
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Abstractions.Sending;
using EdgeGateway.Application.Configuration;
using EdgeGateway.Application.Sending;
using EdgeGateway.Application.Sending.Models;
using EdgeGateway.Domain.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EdgeGateway.Tests.Unit;

/// <summary>覆盖可靠队列对发送通道配置版本的隔离处理。</summary>
public sealed class ChannelVersionReplayTests
{
    [Fact]
    public async Task OfflineTransport_DoesNotClaimReliableMessageUntilTransportIsReady()
    {
        var store = new ClaimTrackingReliableStore();
        var strategy = new OfflineTransportStrategy();
        var channel = new Channel { Id = 20, Name = "离线 MQTT 通道", Protocol = SendProtocol.Mqtt, MaxRetries = 1 };
        var runtime = new ChannelSendRuntime(
            channel.Id,
            channel.Name,
            strategy,
            NullLogger.Instance,
            sendIntervalMs: 0,
            sendTimeoutMs: 1000,
            sendConcurrencyLimiter: new SemaphoreSlim(1, 1),
            timeProvider: TimeProvider.System,
            channel: channel,
            enableOfflineStorage: true,
            channelVersion: "offline-version",
            reliableMessageStore: store,
            reliableQueueOptions: new ReliableQueueOptions { PollIntervalMs = 100 });

        try
        {
            await strategy.RepeatedReadinessChecks.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(0, store.ClaimCount);
        }
        finally
        {
            await runtime.StopAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task ChannelReload_ExpiresOldVersionWithoutSendingToNewTarget()
    {
        var store = new StaleVersionStore();
        var strategy = new RecordingSendStrategy();
        var channel = new Channel { Id = 19, Name = "New destination", Protocol = SendProtocol.Mqtt, MaxRetries = 3 };
        var runtime = new ChannelSendRuntime(
            channel.Id,
            channel.Name,
            strategy,
            NullLogger.Instance,
            sendIntervalMs: 0,
            sendTimeoutMs: 1000,
            sendConcurrencyLimiter: new SemaphoreSlim(1, 1),
            timeProvider: TimeProvider.System,
            channel: channel,
            enableOfflineStorage: true,
            channelVersion: "current-version",
            reliableMessageStore: store,
            reliableQueueOptions: new ReliableQueueOptions { PollIntervalMs = 100 });

        try
        {
            await store.Expired.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal("old-message", store.ExpiredMessageId);
            Assert.Contains("configuration changed", store.ExpiredReason, StringComparison.Ordinal);
            Assert.Equal(0, strategy.SendCount);
        }
        finally
        {
            await runtime.StopAsync(TimeSpan.FromSeconds(2));
        }
    }

    /// <summary>只返回一条旧版本可靠消息，并记录工作器将其标记为不可重放。</summary>
    private sealed class StaleVersionStore : IReliableMessageStore
    {
        private int _claimed;
        public TaskCompletionSource Expired { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? ExpiredMessageId { get; private set; }
        public string? ExpiredReason { get; private set; }
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> EnqueueAsync(ReliableQueueMessage message, long maxStorageBytes, TimeSpan terminalRetention, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<ReliableQueueMessage?> ClaimNextAsync(int channelId, DateTimeOffset now, DateTimeOffset leaseUntil, int maxRetries, CancellationToken cancellationToken = default) =>
            Task.FromResult(Interlocked.Exchange(ref _claimed, 1) == 0
                ? new ReliableQueueMessage { MessageId = "old-message", ChannelId = channelId, ChannelVersion = "old-version", Payload = "[]", CreatedAt = now, ExpiresAt = now.AddHours(1) }
                : null);
        public Task MarkAcknowledgedAsync(string messageId, DateTimeOffset acknowledgedAt, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MarkExpiredAsync(string messageId, string reason, CancellationToken cancellationToken = default)
        {
            ExpiredMessageId = messageId;
            ExpiredReason = reason;
            Expired.TrySetResult();
            return Task.CompletedTask;
        }
        public Task ScheduleRetryAsync(string messageId, int retryCount, int maxRetries, DateTimeOffset nextRetryAt, string error, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ExpireChannelAsync(int channelId, string reason, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CleanupAsync(DateTimeOffset now, TimeSpan terminalRetention, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ReliableQueueStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new ReliableQueueStatistics(1, 0, 0, 0, 0));
        public Task CheckpointAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    /// <summary>记录发送调用次数，确认旧配置负载未抵达新目标。</summary>
    private sealed class RecordingSendStrategy : ISendStrategy
    {
        private int _sendCount;
        public int SendCount => Volatile.Read(ref _sendCount);
        public string ProtocolName => "Mqtt";
        public Task InitializeAsync(Channel channel, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<SendResult> SendAsync(SendPackage package, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _sendCount);
            return Task.FromResult(SendResult.Success(package.DataList.Count()));
        }
        public Task DisposeAsync() => Task.CompletedTask;
    }

    /// <summary>模拟 Broker 持续离线并记录可靠 Worker 是否在连接前领取了消息。</summary>
    private sealed class OfflineTransportStrategy : ISendStrategy, ITransportAwareSendStrategy
    {
        private int _readinessCheckCount;
        public TaskCompletionSource RepeatedReadinessChecks { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ProtocolName => "Mqtt";
        public Task InitializeAsync(Channel channel, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> EnsureTransportReadyAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _readinessCheckCount) >= 2)
                RepeatedReadinessChecks.TrySetResult();
            return Task.FromResult(false);
        }
        public Task<SendResult> SendAsync(SendPackage package, CancellationToken cancellationToken = default) =>
            Task.FromResult(SendResult.Failure("Broker 离线", countsAsDeliveryAttempt: false));
        public Task DisposeAsync() => Task.CompletedTask;
    }

    /// <summary>记录可靠队列领取次数，确保传输未就绪时消息仍留在持久化队列中。</summary>
    private sealed class ClaimTrackingReliableStore : IReliableMessageStore
    {
        private int _claimCount;
        public int ClaimCount => Volatile.Read(ref _claimCount);
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> EnqueueAsync(ReliableQueueMessage message, long maxStorageBytes, TimeSpan terminalRetention, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<ReliableQueueMessage?> ClaimNextAsync(int channelId, DateTimeOffset now, DateTimeOffset leaseUntil, int maxRetries, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _claimCount);
            return Task.FromResult<ReliableQueueMessage?>(null);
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
