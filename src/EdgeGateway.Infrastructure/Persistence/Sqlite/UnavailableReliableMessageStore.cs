// 业务说明：在可靠队列存储不可用时显式拒绝持久化请求，防止上游把未落库消息误认为已可靠接受。
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Sending.Models;

namespace EdgeGateway.Infrastructure.Persistence.Sqlite;

/// <summary>明确拒绝在内存型配置库环境启用跨重启可靠投递。</summary>
public sealed class UnavailableReliableMessageStore : IReliableMessageStore
{
    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<bool> EnqueueAsync(ReliableQueueMessage message, long maxStorageBytes, TimeSpan terminalRetention, CancellationToken cancellationToken = default) => Task.FromResult(false);
    public Task<ReliableQueueMessage?> ClaimNextAsync(int channelId, DateTimeOffset now, DateTimeOffset leaseUntil, int maxRetries, CancellationToken cancellationToken = default) => Task.FromResult<ReliableQueueMessage?>(null);
    public Task MarkAcknowledgedAsync(string messageId, DateTimeOffset acknowledgedAt, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task MarkExpiredAsync(string messageId, string reason, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ScheduleRetryAsync(string messageId, int retryCount, int maxRetries, DateTimeOffset nextRetryAt, string error, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ExpireChannelAsync(int channelId, string reason, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task CleanupAsync(DateTimeOffset now, TimeSpan terminalRetention, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<ReliableQueueStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new ReliableQueueStatistics(0, 0, 0, 0, 0));
    public Task CheckpointAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}
