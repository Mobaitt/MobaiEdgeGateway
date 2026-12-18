// 业务说明：本持久化模块将发送通道与点位之间的映射关系映射到 SQLite 数据，负责查询、事务、迁移或恢复，不改变领域业务语义。
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Domain.Channels;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EdgeGateway.Infrastructure.Persistence.Repositories;

/// <summary>
/// 通道-数据点映射关系仓储实现（EF Core + SQLite）
/// </summary>
public class ChannelMappingRepository : IChannelMappingRepository
{
    private readonly GatewayDbContext _db;

    public ChannelMappingRepository(GatewayDbContext db) => _db = db;

    /// <inheritdoc/>
    public async Task<IEnumerable<ChannelDataPointMapping>> GetByChannelIdAsync(int channelId) =>
        await _db.ChannelDataPointMappings
            .Include(m => m.DataPoint)
            .Where(m => m.ChannelId == channelId)
            .ToListAsync();

    /// <summary>分页查询通道映射</summary>
    public async Task<(List<ChannelDataPointMapping> Items, int Total)> GetPagedByChannelIdAsync(int channelId, int page, int pageSize, string? search = null, bool? isEnabled = null)
    {
        var query = _db.ChannelDataPointMappings
            .Include(m => m.DataPoint)
            .Where(m => m.ChannelId == channelId)
            .AsQueryable();

        // 搜索过滤
        if (!string.IsNullOrEmpty(search))
        {
            query = query.Where(m =>
                (m.DataPointTag != null && m.DataPointTag.Contains(search)) ||
                (m.DataPointName != null && m.DataPointName.Contains(search)) ||
                (m.DataPoint!.Tag.Contains(search)) ||
                (m.DataPoint.Name.Contains(search)));
        }

        // 启用状态过滤
        if (isEnabled.HasValue)
        {
            query = query.Where(m => m.IsEnabled == isEnabled.Value);
        }

        // 获取总数
        var total = await query.CountAsync();

        // 分页查询
        var items = await query
            .OrderByDescending(m => m.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        return (items, total);
    }

    /// <inheritdoc/>
    public async Task<IEnumerable<ChannelDataPointMapping>> GetByDataPointIdAsync(int dataPointId) =>
        await _db.ChannelDataPointMappings
            .Include(m => m.Channel)
            .Where(m => m.DataPointId == dataPointId)
            .ToListAsync();

    /// <inheritdoc/>
    public Task<ChannelDataPointMapping?> GetByIdAsync(int id) =>
        _db.ChannelDataPointMappings
            .Include(mapping => mapping.Channel)
            .SingleOrDefaultAsync(mapping => mapping.Id == id);

    /// <inheritdoc/>
    public async Task<ChannelDataPointMapping> AddAsync(ChannelDataPointMapping mapping)
    {
        mapping.CreatedAt = DateTime.UtcNow;
        _db.ChannelDataPointMappings.Add(mapping);
        await _db.SaveChangesAsync();
        return mapping;
    }

    /// <inheritdoc/>
    public async Task AddRangeAsync(IEnumerable<ChannelDataPointMapping> mappings)
    {
        var list = mappings.ToList();
        list.ForEach(m => m.CreatedAt = DateTime.UtcNow);
        await _db.ChannelDataPointMappings.AddRangeAsync(list);
        await _db.SaveChangesAsync();
    }

    /// <summary>把新增点位映射和路由待恢复记录放进同一配置库事务。</summary>
    public Task AddRangeWithOperationAsync(IEnumerable<ChannelDataPointMapping> mappings,
        ChannelConfigurationOperation operation, CancellationToken cancellationToken = default) =>
        ExecuteAtomicAsync(async () =>
        {
            await ChannelOperationRevisionWriter.PrepareAsync(_db, operation, cancellationToken);
            var list = mappings.ToList();
            list.ForEach(mapping => mapping.CreatedAt = DateTime.UtcNow);
            await _db.ChannelDataPointMappings.AddRangeAsync(list, cancellationToken);
            await _db.ChannelConfigurationOperations.AddAsync(operation, cancellationToken);
            await _db.SaveChangesAsync(cancellationToken);
        });

    /// <inheritdoc/>
    public async Task DeleteAsync(int id)
    {
        var mapping = await _db.ChannelDataPointMappings.FindAsync(id);
        if (mapping != null)
        {
            _db.ChannelDataPointMappings.Remove(mapping);
            await _db.SaveChangesAsync();
        }
    }

    /// <summary>把映射删除和需要重新应用的路由记录放进同一配置库事务。</summary>
    public Task DeleteWithOperationAsync(int id, ChannelConfigurationOperation operation,
        CancellationToken cancellationToken = default) =>
        ExecuteAtomicAsync(async () =>
        {
            await ChannelOperationRevisionWriter.PrepareAsync(_db, operation, cancellationToken);
            var mapping = await _db.ChannelDataPointMappings.FindAsync([id], cancellationToken);
            if (mapping is not null)
                _db.ChannelDataPointMappings.Remove(mapping);
            await _db.ChannelConfigurationOperations.AddAsync(operation, cancellationToken);
            await _db.SaveChangesAsync(cancellationToken);
        });

    private async Task ExecuteAtomicAsync(Func<Task> operation)
    {
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? transaction = null;
        try
        {
            // BeginTransaction 也可能因外部写锁失败，必须和 SaveChanges、Commit 一样分类。
            transaction = await _db.Database.BeginTransactionAsync();
            await operation();
            await transaction!.CommitAsync();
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
