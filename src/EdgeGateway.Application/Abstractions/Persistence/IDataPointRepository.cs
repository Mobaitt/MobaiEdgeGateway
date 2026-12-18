// 业务说明：本契约模块声明点位配置、实时值、诊断与控制所依赖的接口边界，使应用业务不直接依赖具体协议或存储实现。
using EdgeGateway.Domain.DataPoints;

namespace EdgeGateway.Application.Abstractions.Persistence;

/// <summary>
/// 数据点仓储接口
/// 定义数据点实体的持久化操作契约
/// </summary>
public interface IDataPointRepository
{
    /// <summary>根据ID获取数据点</summary>
    Task<DataPoint?> GetByIdAsync(int id);

    /// <summary>读取点位当前已提交配置快照；控制和版本检查使用此方法。</summary>
    Task<DataPoint?> GetFreshByIdAsync(int id, CancellationToken cancellationToken = default) => GetByIdAsync(id);

    Task<DataPoint?> GetByTagAsync(string tag);

    /// <summary>按 Tag 读取最新点位映射，避免控制请求从旧跟踪实体解析目标。</summary>
    Task<DataPoint?> GetFreshByTagAsync(string tag, CancellationToken cancellationToken = default) => GetByTagAsync(tag);

    /// <summary>获取指定设备下的所有数据点</summary>
    Task<IEnumerable<DataPoint>> GetByDeviceIdAsync(int deviceId);

    Task<(List<DataPoint> Items, int Total, int EnabledTotal)> GetPagedByDeviceIdAsync(
        int deviceId,
        int page,
        int pageSize,
        string? search = null,
        int? dataType = null,
        bool? isEnabled = null);

    /// <summary>新增数据点</summary>
    Task<DataPoint> AddAsync(DataPoint dataPoint);

    /// <summary>更新数据点信息</summary>
    Task UpdateAsync(DataPoint dataPoint);

    /// <summary>一次事务保存模板套用产生的全部新增和更新。</summary>
    Task SaveRangeAsync(IReadOnlyCollection<DataPoint> dataPoints, CancellationToken cancellationToken = default);

    /// <summary>删除数据点（级联删除相关映射关系）</summary>
    Task DeleteAsync(int id);
}
