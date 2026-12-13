// 业务说明：本契约模块声明设备配置、运行状态与生命周期所依赖的接口边界，使应用业务不直接依赖具体协议或存储实现。
using EdgeGateway.Domain.Devices;

namespace EdgeGateway.Application.Abstractions.Persistence;

/// <summary>
/// 设备仓储接口
/// 定义设备实体的持久化操作契约
/// </summary>
public interface IDeviceRepository
{
    /// <summary>根据ID获取设备（含数据点导航属性）</summary>
    Task<Device?> GetByIdAsync(int id);

    /// <summary>读取设备当前已提交配置快照；控制和版本检查使用此方法，不能依赖旧跟踪实体。</summary>
    Task<Device?> GetFreshByIdAsync(int id, CancellationToken cancellationToken = default) => GetByIdAsync(id);

    /// <summary>获取所有设备（含数据点导航属性）</summary>
    Task<IEnumerable<Device>> GetAllAsync();

    /// <summary>获取所有已启用的设备（含已启用的数据点）</summary>
    Task<IEnumerable<Device>> GetEnabledAsync();

    /// <summary>新增设备</summary>
    Task<Device> AddAsync(Device device);

    /// <summary>更新设备信息</summary>
    Task UpdateAsync(Device device);

    /// <summary>删除设备（级联删除其数据点和映射关系）</summary>
    Task DeleteAsync(int id);
}
