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
        .Where(operation => operation.Status == "PendingApply")
        .OrderBy(operation => operation.CreatedAt)
        .ToListAsync(cancellationToken);

    public async Task UpdateOperationStatusAsync(string operationId, string status, string? failure,
        CancellationToken cancellationToken = default)
    {
        if (status is not ("PendingApply" or "Applied"))
            throw new ArgumentOutOfRangeException(nameof(status));
        var operation = await _db.ChannelConfigurationOperations.SingleOrDefaultAsync(
            item => item.OperationId == operationId, cancellationToken);
        if (operation is null)
            throw new InvalidOperationException("通道变更恢复记录不存在。");
        operation.Status = status;
        operation.Attempts++;
        operation.LastFailure = string.IsNullOrWhiteSpace(failure) ? null : failure[..Math.Min(failure.Length, 500)];
        operation.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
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
