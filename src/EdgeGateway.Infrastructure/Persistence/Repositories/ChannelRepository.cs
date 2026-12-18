// 业务说明：本持久化模块将发送通道的数据路由、排队与协议投递映射到 SQLite 数据，负责查询、事务、迁移或恢复，不改变领域业务语义。
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Sending;
using EdgeGateway.Domain.Channels;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EdgeGateway.Infrastructure.Persistence.Repositories;

/// <summary>
/// 发送通道仓储实现（EF Core + SQLite）
/// </summary>
public class ChannelRepository : IChannelRepository
{
    private readonly GatewayDbContext _db;

    public ChannelRepository(GatewayDbContext db) => _db = db;

    /// <inheritdoc/>
    public async Task<Channel?> GetByIdAsync(int id) =>
        await _db.Channels
            .Include(c => c.DataPointMappings)
            .FirstOrDefaultAsync(c => c.Id == id);

    /// <inheritdoc/>
    /// <summary>无跟踪查询，用于获取原始值进行比较</summary>
    public async Task<Channel?> GetByIdNoTrackingAsync(int id) =>
        await _db.Channels
            .AsNoTracking()
            .Include(c => c.DataPointMappings)
            .FirstOrDefaultAsync(c => c.Id == id);

    /// <summary>按通道读取最新已提交配置及映射，用于独立发布单条路由快照。</summary>
    public Task<Channel?> GetByIdForRoutingAsync(int id, CancellationToken cancellationToken = default) =>
        _db.Channels.AsNoTracking()
            .Include(channel => channel.DataPointMappings)
                .ThenInclude(mapping => mapping.DataPoint)
                    .ThenInclude(point => point!.Device)
            .SingleOrDefaultAsync(channel => channel.Id == id, cancellationToken);

    /// <inheritdoc/>
    public async Task<IEnumerable<Channel>> GetAllAsync()
    {
        var channels = await _db.Channels.ToListAsync();
        
        // 加载点位映射
        foreach (var channel in channels)
        {
            channel.DataPointMappings = await _db.ChannelDataPointMappings
                .Where(m => m.ChannelId == channel.Id && m.DataPointId.HasValue)
                .Include(m => m.DataPoint)
                .ToListAsync();

        }
        
        return channels;
    }

    /// <inheritdoc/>
    public async Task<IEnumerable<Channel>> GetEnabledAsync() =>
        await _db.Channels
            .Where(c => c.IsEnabled)
            .ToListAsync();

    /// <inheritdoc/>
    /// <remarks>
    /// 加载通道时同时 Include 映射关系及数据点详情
    /// 供发送服务（DataSendService）使用，避免多次查询
    /// </remarks>
    public async Task<IEnumerable<Channel>> GetEnabledWithMappingsAsync()
    {
        var channels = await _db.Channels
            .Where(c => c.IsEnabled)
            .ToListAsync();
        
        // 加载点位映射
        foreach (var channel in channels)
        {
            // 加载普通数据点映射
            channel.DataPointMappings = await _db.ChannelDataPointMappings
                .Where(m => m.ChannelId == channel.Id && m.IsEnabled && m.DataPointId.HasValue)
                .Include(m => m.DataPoint)
                .ToListAsync();

        }
        
        return channels;
    }

    /// <inheritdoc/>
    public async Task<Channel> AddAsync(Channel channel)
    {
        channel.CreatedAt = DateTime.UtcNow;
        _db.Channels.Add(channel);
        await _db.SaveChangesAsync();
        return channel;
    }

    /// <inheritdoc/>
    public async Task UpdateAsync(Channel channel)
    {
        _db.Channels.Update(channel);
        await _db.SaveChangesAsync();
    }

    /// <summary>在通道配置事务中同时写入待应用记录，避免保存后崩溃丢失恢复意图。</summary>
    public Task<ChannelConfigurationOperation> UpdateWithOperationAsync(Channel channel, string operationType,
        string? oldFingerprint, string? newFingerprint, CancellationToken cancellationToken = default) =>
        ExecuteAtomicAsync(async () =>
        {
            var operation = NewOperation(channel.Id, operationType, oldFingerprint, newFingerprint);
            await ChannelOperationRevisionWriter.PrepareAsync(_db, operation, cancellationToken);
            _db.Channels.Update(channel);
            await _db.ChannelConfigurationOperations.AddAsync(operation, cancellationToken);
            await _db.SaveChangesAsync(cancellationToken);
            return operation;
        });

    /// <inheritdoc/>
    public async Task DeleteAsync(int id)
    {
        var channel = await _db.Channels.FindAsync(id);
        if (channel != null)
        {
            _db.Channels.Remove(channel);
            await _db.SaveChangesAsync();
        }
    }

    /// <summary>在同一事务中删除通道配置并写入清理可靠队列的墓碑。</summary>
    public Task<ChannelConfigurationOperation> DeleteWithOperationAsync(int id, string? oldFingerprint,
        CancellationToken cancellationToken = default) =>
        ExecuteAtomicAsync(async () =>
        {
            var operation = NewOperation(id, "Delete", oldFingerprint, null);
            await ChannelOperationRevisionWriter.PrepareAsync(_db, operation, cancellationToken);
            var channel = await _db.Channels.FindAsync([id], cancellationToken);
            if (channel is not null)
                _db.Channels.Remove(channel);
            await _db.ChannelConfigurationOperations.AddAsync(operation, cancellationToken);
            await _db.SaveChangesAsync(cancellationToken);
            return operation;
        });

    public async Task<IReadOnlyList<ChannelConfigurationOperation>> GetPendingOperationsAsync(
        CancellationToken cancellationToken = default) => await _db.ChannelConfigurationOperations
        .AsNoTracking()
        .Where(operation => operation.Status == ChannelConfigurationOperation.PendingApplyStatus ||
            (operation.Status == ChannelConfigurationOperation.RetryWaitingStatus &&
             (operation.NextAttemptAtUtc == null || operation.NextAttemptAtUtc <= DateTime.UtcNow)))
        .OrderBy(operation => operation.TargetRevision)
        .ThenBy(operation => operation.CreatedAt)
        .Take(100)
        .ToListAsync(cancellationToken);

    public Task<ChannelConfigurationOperation?> GetOperationByIdAsync(
        string operationId, CancellationToken cancellationToken = default) =>
        _db.ChannelConfigurationOperations.AsNoTracking()
            .SingleOrDefaultAsync(item => item.OperationId == operationId, cancellationToken);

    /// <summary>按每个通道单调代际读取最新操作，使重载页面不依赖浏览器内存中的旧响应。</summary>
    public async Task<IReadOnlyList<ChannelConfigurationOperation>> GetLatestOperationsAsync(
        CancellationToken cancellationToken = default) => await _db.ChannelConfigurationOperations
        .AsNoTracking()
        .Where(operation => !_db.ChannelConfigurationOperations.Any(later =>
            later.ChannelId == operation.ChannelId &&
            (later.TargetRevision > operation.TargetRevision ||
             (later.TargetRevision == operation.TargetRevision && later.CreatedAt > operation.CreatedAt) ||
             (later.TargetRevision == operation.TargetRevision && later.CreatedAt == operation.CreatedAt &&
              later.OperationId.CompareTo(operation.OperationId) > 0))))
        .OrderBy(operation => operation.ChannelId)
        .ToListAsync(cancellationToken);

    /// <summary>按通道读取当前最高代际操作，包含删除后保留的队列清理墓碑。</summary>
    public Task<ChannelConfigurationOperation?> GetLatestOperationForChannelAsync(
        int channelId, CancellationToken cancellationToken = default) => _db.ChannelConfigurationOperations
        .AsNoTracking()
        .Where(operation => operation.ChannelId == channelId)
        .OrderByDescending(operation => operation.TargetRevision)
        .ThenByDescending(operation => operation.CreatedAt)
        .ThenByDescending(operation => operation.OperationId)
        .FirstOrDefaultAsync(cancellationToken);

    public async Task<long> GetLatestOperationRevisionAsync(int channelId, CancellationToken cancellationToken = default) =>
        await _db.ChannelConfigurationOperations
            .Where(item => item.ChannelId == channelId)
            .Select(item => (long?)item.TargetRevision)
            .MaxAsync(cancellationToken) ?? 0;

    public async Task<bool> TryTransitionOperationAsync(
        string operationId,
        long targetRevision,
        string expectedStatus,
        string status,
        string? failure,
        DateTime? nextAttemptAtUtc,
        DateTime? completedAtUtc,
        CancellationToken cancellationToken = default)
    {
        if (status is not (ChannelConfigurationOperation.RetryWaitingStatus or
            ChannelConfigurationOperation.AppliedStatus or ChannelConfigurationOperation.SupersededStatus or
            ChannelConfigurationOperation.NeedsAttentionStatus))
            throw new ArgumentOutOfRangeException(nameof(status));
        if (expectedStatus is not (ChannelConfigurationOperation.PendingApplyStatus or ChannelConfigurationOperation.RetryWaitingStatus))
            throw new ArgumentOutOfRangeException(nameof(expectedStatus));

        var safeFailure = string.IsNullOrWhiteSpace(failure) ? null : failure[..Math.Min(failure.Length, 500)];
        var now = DateTime.UtcNow;
        var affected = await _db.ChannelConfigurationOperations
            .Where(item => item.OperationId == operationId && item.TargetRevision == targetRevision && item.Status == expectedStatus)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, status)
                .SetProperty(item => item.Attempts, item => item.Attempts + 1)
                .SetProperty(item => item.FailureStreak,
                    item => status == ChannelConfigurationOperation.AppliedStatus ||
                            status == ChannelConfigurationOperation.SupersededStatus ? 0 : item.FailureStreak + 1)
                .SetProperty(item => item.LastFailure, safeFailure)
                .SetProperty(item => item.NextAttemptAtUtc, nextAttemptAtUtc)
                .SetProperty(item => item.CompletedAtUtc, completedAtUtc)
                .SetProperty(item => item.UpdatedAt, now), cancellationToken);
        return affected == 1;
    }

    public async Task<bool> TryScheduleManualRetryAsync(
        string operationId,
        long targetRevision,
        CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var affected = await _db.ChannelConfigurationOperations
            .Where(item => item.OperationId == operationId && item.TargetRevision == targetRevision &&
                           item.Status == ChannelConfigurationOperation.NeedsAttentionStatus)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, ChannelConfigurationOperation.PendingApplyStatus)
                .SetProperty(item => item.FailureStreak, 0)
                .SetProperty(item => item.NextAttemptAtUtc, (DateTime?)null)
                .SetProperty(item => item.CompletedAtUtc, (DateTime?)null)
                .SetProperty(item => item.UpdatedAt, now), cancellationToken);
        return affected == 1;
    }

    private static ChannelConfigurationOperation NewOperation(int channelId, string operationType,
        string? oldFingerprint, string? newFingerprint) => new()
    {
        OperationId = Guid.NewGuid().ToString("N"),
        ChannelId = channelId,
        OperationType = operationType,
        OldFingerprint = oldFingerprint,
        NewFingerprint = newFingerprint,
        Status = "PendingApply",
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow
    };

    private async Task<T> ExecuteAtomicAsync<T>(Func<Task<T>> operation)
    {
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? transaction = null;
        try
        {
            // BeginTransaction 也可能因外部写锁失败，必须放在统一错误分类边界内。
            transaction = await _db.Database.BeginTransactionAsync();
            var result = await operation();
            await transaction!.CommitAsync();
            return result;
        }
        catch (Exception exception)
        {
            var failure = exception;
            if (transaction is not null)
            {
                try { await transaction.RollbackAsync(); }
                catch (Exception rollbackError) { failure = new AggregateException(exception, rollbackError); }
            }
            _db.ChangeTracker.Clear();
            if (SqliteFailureClassifier.ContainsSqliteFailure(failure))
                throw SqliteFailureClassifier.Translate(failure);
            throw;
        }
        finally
        {
            if (transaction is not null)
                await transaction.DisposeAsync();
        }
    }
}
