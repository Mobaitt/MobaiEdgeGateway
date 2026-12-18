// 业务说明：本契约模块声明发送通道与点位之间的映射关系所依赖的接口边界，使应用业务不直接依赖具体协议或存储实现。
using EdgeGateway.Domain.Channels;

namespace EdgeGateway.Application.Abstractions.Persistence;

/// <summary>
/// 通道-数据点映射关系仓储接口
/// 定义 ChannelDataPointMapping 的持久化操作契约
/// </summary>
public interface IChannelMappingRepository
{
    /// <summary>获取指定通道的所有数据点映射（含数据点导航属性）</summary>
    Task<IEnumerable<ChannelDataPointMapping>> GetByChannelIdAsync(int channelId);

    Task<(List<ChannelDataPointMapping> Items, int Total)> GetPagedByChannelIdAsync(
        int channelId,
        int page,
        int pageSize,
        string? search = null,
        bool? isEnabled = null);

    /// <summary>获取指定数据点的所有通道映射（含通道导航属性）</summary>
    Task<IEnumerable<ChannelDataPointMapping>> GetByDataPointIdAsync(int dataPointId);

    /// <summary>按映射 ID 读取其所属通道，用于修改映射前关闭对应的发送入口。</summary>
    Task<ChannelDataPointMapping?> GetByIdAsync(int id);

    /// <summary>新增单条映射关系</summary>
    Task<ChannelDataPointMapping> AddAsync(ChannelDataPointMapping mapping);

    /// <summary>
    /// 批量新增映射关系（绑定多个数据点到同一通道）
    /// </summary>
    Task AddRangeAsync(IEnumerable<ChannelDataPointMapping> mappings);

    /// <summary>在同一事务中保存映射变化和对应的通道路由恢复记录。</summary>
    Task AddRangeWithOperationAsync(IEnumerable<ChannelDataPointMapping> mappings,
        ChannelConfigurationOperation operation, CancellationToken cancellationToken = default);

    /// <summary>删除映射关系</summary>
    Task DeleteAsync(int id);

    /// <summary>在同一事务中删除映射并记录需重新发布的通道路由。</summary>
    Task DeleteWithOperationAsync(int id, ChannelConfigurationOperation operation,
        CancellationToken cancellationToken = default);
}
