// 业务说明：定义遥测可靠队列的持久化、租约领取、确认和终态清理边界。
using EdgeGateway.Application.Sending.Models;

namespace EdgeGateway.Application.Abstractions.Persistence;

/// <summary>独立持久化遥测队列的存取边界。</summary>
public interface IReliableMessageStore
{
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <returns>false when the configured payload quota would be exceeded.</returns>
    Task<bool> EnqueueAsync(
        ReliableQueueMessage message,
        long maxStorageBytes,
        TimeSpan terminalRetention,
        CancellationToken cancellationToken = default);

    Task<ReliableQueueMessage?> ClaimNextAsync(
        int channelId,
        DateTimeOffset now,
        DateTimeOffset leaseUntil,
        int maxRetries,
        CancellationToken cancellationToken = default);

    Task MarkAcknowledgedAsync(string messageId, DateTimeOffset acknowledgedAt, CancellationToken cancellationToken = default);

    Task MarkExpiredAsync(string messageId, string reason, CancellationToken cancellationToken = default);

    Task ScheduleRetryAsync(
        string messageId,
        int retryCount,
        int maxRetries,
        DateTimeOffset nextRetryAt,
        string error,
        CancellationToken cancellationToken = default);

    Task ExpireChannelAsync(int channelId, string reason, CancellationToken cancellationToken = default);

    Task CleanupAsync(DateTimeOffset now, TimeSpan terminalRetention, CancellationToken cancellationToken = default);

    Task<ReliableQueueStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default);

    Task CheckpointAsync(CancellationToken cancellationToken = default);
}
