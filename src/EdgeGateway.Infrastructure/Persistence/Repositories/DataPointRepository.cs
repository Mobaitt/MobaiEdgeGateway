// 业务说明：本持久化模块将点位配置、实时值、诊断与控制映射到 SQLite 数据，负责查询、事务、迁移或恢复，不改变领域业务语义。
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EdgeGateway.Infrastructure.Persistence.Repositories;

/// <summary>
/// 数据点仓储实现（EF Core + SQLite）
/// </summary>
public class DataPointRepository : IDataPointRepository
{
    private readonly GatewayDbContext _db;

    public DataPointRepository(GatewayDbContext db) => _db = db;

    /// <inheritdoc/>
    public async Task<DataPoint?> GetByIdAsync(int id) =>
        await _db.DataPoints.FindAsync(id);

    /// <summary>以无跟踪查询读取点位已提交配置，防止 EF 本地跟踪缓存掩盖其他事务更新。</summary>
    public Task<DataPoint?> GetFreshByIdAsync(int id, CancellationToken cancellationToken = default) =>
        _db.DataPoints.AsNoTracking().SingleOrDefaultAsync(point => point.Id == id, cancellationToken);

    public async Task<DataPoint?> GetByTagAsync(string tag) =>
        await _db.DataPoints.FirstOrDefaultAsync(dp => dp.Tag == tag);

    /// <summary>按 Tag 从数据库读取最新点位归属，不复用当前上下文中的跟踪对象。</summary>
    public Task<DataPoint?> GetFreshByTagAsync(string tag, CancellationToken cancellationToken = default) =>
        _db.DataPoints.AsNoTracking().SingleOrDefaultAsync(point => point.Tag == tag, cancellationToken);

    /// <inheritdoc/>
    public async Task<IEnumerable<DataPoint>> GetByDeviceIdAsync(int deviceId) =>
        await _db.DataPoints
            .Where(dp => dp.DeviceId == deviceId)
            .ToListAsync();

    /// <summary>分页查询设备数据点</summary>
    public async Task<(List<DataPoint> Items, int Total, int EnabledTotal)> GetPagedByDeviceIdAsync(int deviceId, int page, int pageSize, string? search = null, int? dataType = null, bool? isEnabled = null)
    {
        var query = _db.DataPoints
            .Where(dp => dp.DeviceId == deviceId)
            .AsQueryable();

        // 搜索过滤
        if (!string.IsNullOrEmpty(search))
        {
            query = query.Where(dp =>
                dp.Tag.Contains(search) ||
                dp.Name.Contains(search) ||
                dp.Address.Contains(search) ||
                dp.Description!.Contains(search));
        }

        // 数据类型过滤
        if (dataType.HasValue)
        {
            query = query.Where(dp => (int)dp.DataType == dataType.Value);
        }

        // 启用状态过滤
        if (isEnabled.HasValue)
        {
            query = query.Where(dp => dp.IsEnabled == isEnabled.Value);
        }

        // 获取总数
        var total = await query.CountAsync();
        // 汇总当前筛选范围内已启用点位数量，避免前端只按当前页统计。
        var enabledTotal = await query.CountAsync(dp => dp.IsEnabled);

        // 分页查询
        var items = await query
            .OrderByDescending(dp => dp.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        return (items, total, enabledTotal);
    }

    /// <inheritdoc/>
    public async Task<DataPoint> AddAsync(DataPoint dataPoint)
    {
        dataPoint.CreatedAt = DateTime.UtcNow;
        _db.DataPoints.Add(dataPoint);
        await _db.SaveChangesAsync();
        return dataPoint;
    }

    /// <inheritdoc/>
    public async Task UpdateAsync(DataPoint dataPoint)
    {
        var trackedPoint = _db.DataPoints.Local.FirstOrDefault(point => point.Id == dataPoint.Id);
        if (trackedPoint is null)
        {
            _db.DataPoints.Update(dataPoint);
        }
        else
        {
            // 服务层可能已通过唯一性检查跟踪同一行；合并标量值而不附加第二个同 ID 实体。
            _db.Entry(trackedPoint).CurrentValues.SetValues(dataPoint);
        }
        await _db.SaveChangesAsync();
    }

    /// <inheritdoc/>
    public async Task SaveRangeAsync(IReadOnlyCollection<DataPoint> dataPoints, CancellationToken cancellationToken = default)
    {
        foreach (var point in dataPoints)
        {
            if (point.Id == 0) _db.DataPoints.Add(point);
            else _db.Entry(point).State = EntityState.Modified;
        }
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task DeleteAsync(int id)
    {
        var dp = await _db.DataPoints.FindAsync(id);
        if (dp != null)
        {
            _db.DataPoints.Remove(dp);
            await _db.SaveChangesAsync();
        }
    }
}
