// 业务说明：在通道配置事务中分配单调代际，并将尚未执行的旧意图终结为已覆盖。
using EdgeGateway.Domain.Channels;
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EdgeGateway.Infrastructure.Persistence.Repositories;

/// <summary>为通道变更生成持久目标代际，避免重启恢复执行过时配置。</summary>
internal static class ChannelOperationRevisionWriter
{
    public static async Task PrepareAsync(
        GatewayDbContext db,
        ChannelConfigurationOperation operation,
        CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var pending = await db.ChannelConfigurationOperations
            .Where(item => item.ChannelId == operation.ChannelId &&
                           (item.Status == ChannelConfigurationOperation.PendingApplyStatus ||
                            item.Status == ChannelConfigurationOperation.RetryWaitingStatus))
            .ToListAsync(cancellationToken);
        foreach (var previous in pending)
        {
            previous.Status = ChannelConfigurationOperation.SupersededStatus;
            previous.NextAttemptAtUtc = null;
            previous.CompletedAtUtc = now;
            previous.UpdatedAt = now;
            previous.LastFailure = "被较新的通道配置代际覆盖。";
        }

        var latestRevision = await db.ChannelConfigurationOperations
            .Where(item => item.ChannelId == operation.ChannelId)
            .Select(item => (long?)item.TargetRevision)
            .MaxAsync(cancellationToken) ?? 0;
        operation.TargetRevision = checked(latestRevision + 1);
        operation.Status = ChannelConfigurationOperation.PendingApplyStatus;
        operation.Attempts = 0;
        operation.FailureStreak = 0;
        operation.NextAttemptAtUtc = null;
        operation.CompletedAtUtc = null;
        operation.UpdatedAt = now;
    }
}
