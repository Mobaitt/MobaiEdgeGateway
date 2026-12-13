// 业务说明：定义遥测可靠队列的持久化、租约领取、确认和终态清理边界。
using EdgeGateway.Application.Sending.Models;

namespace EdgeGateway.Application.Abstractions.Persistence;

/// <summary>独立持久化遥测队列的存取边界。</summary>
public interface IReliableMessageStore
{
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <returns>配额、磁盘预留空间不足或无法确认磁盘余量时返回 false；只有事务提交成功才返回 true。</returns>
    /// <exception cref="StaleReliableMessageGenerationException">消息路由版本或代际不再处于激活状态。</exception>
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

    /// <summary>按激活中的通道指纹和代际领取消息，旧 Worker 不得触碰新配置的负载。</summary>
    Task<ReliableQueueMessage?> ClaimNextAsync(
        int channelId,
        string channelVersion,
        long channelGeneration,
        DateTimeOffset now,
        DateTimeOffset leaseUntil,
        int maxRetries,
        CancellationToken cancellationToken = default) =>
        ClaimNextAsync(channelId, now, leaseUntil, maxRetries, cancellationToken);

    /// <summary>持久化并返回某通道当前的单调配置代际；实现需隔离旧代际未完成消息。</summary>
    Task<long> ActivateChannelGenerationAsync(int channelId, string channelVersion, CancellationToken cancellationToken = default) =>
        Task.FromResult(1L);

    Task MarkAcknowledgedAsync(string messageId, DateTimeOffset acknowledgedAt, CancellationToken cancellationToken = default);

    /// <summary>仅当消息仍由传入租约持有时确认投递。</summary>
    async Task<bool> MarkAcknowledgedAsync(ReliableQueueMessage message, DateTimeOffset acknowledgedAt, CancellationToken cancellationToken = default)
    {
        await MarkAcknowledgedAsync(message.MessageId, acknowledgedAt, cancellationToken);
        return true;
    }

    Task MarkExpiredAsync(string messageId, string reason, CancellationToken cancellationToken = default);

    /// <summary>仅当消息仍由传入租约持有时将负载转入终态。</summary>
    async Task<bool> MarkExpiredAsync(ReliableQueueMessage message, string reason, CancellationToken cancellationToken = default)
    {
        await MarkExpiredAsync(message.MessageId, reason, cancellationToken);
        return true;
    }

    Task ScheduleRetryAsync(
        string messageId,
        int retryCount,
        int maxRetries,
        DateTimeOffset nextRetryAt,
        string error,
        CancellationToken cancellationToken = default);

    /// <summary>仅当消息仍由传入租约和通道代际持有时提交重试状态。</summary>
    async Task<bool> ScheduleRetryAsync(
        ReliableQueueMessage message,
        int retryCount,
        int maxRetries,
        DateTimeOffset nextRetryAt,
        string error,
        CancellationToken cancellationToken = default)
    {
        await ScheduleRetryAsync(message.MessageId, retryCount, maxRetries, nextRetryAt, error, cancellationToken);
        return true;
    }

    Task ExpireChannelAsync(int channelId, string reason, CancellationToken cancellationToken = default);

    Task CleanupAsync(DateTimeOffset now, TimeSpan terminalRetention, CancellationToken cancellationToken = default);

    Task<ReliableQueueStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default);

    Task CheckpointAsync(CancellationToken cancellationToken = default);
}
