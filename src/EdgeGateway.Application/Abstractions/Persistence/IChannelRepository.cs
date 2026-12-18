// 业务说明：本契约模块声明发送通道的数据路由、排队与协议投递所依赖的接口边界，使应用业务不直接依赖具体协议或存储实现。
using EdgeGateway.Domain.Channels;

namespace EdgeGateway.Application.Abstractions.Persistence;

/// <summary>
/// 发送通道仓储接口
/// 定义发送通道实体的持久化操作契约
/// </summary>
public interface IChannelRepository
{
    /// <summary>根据 ID 获取通道（含数据点映射导航属性）</summary>
    Task<Channel?> GetByIdAsync(int id);

    /// <summary>根据 ID 获取通道（无跟踪，用于获取原始值）</summary>
    Task<Channel?> GetByIdNoTrackingAsync(int id);

    /// <summary>为单通道路由刷新读取已提交配置及映射，避免刷新任务依赖陈旧的全量实体快照。</summary>
    Task<Channel?> GetByIdForRoutingAsync(int id, CancellationToken cancellationToken = default);

    /// <summary>获取所有通道</summary>
    Task<IEnumerable<Channel>> GetAllAsync();

    /// <summary>获取所有已启用的通道</summary>
    Task<IEnumerable<Channel>> GetEnabledAsync();

    /// <summary>
    /// 获取所有已启用的通道及其绑定的数据点映射（含数据点详情）
    /// 用于发送服务查询：该通道需要发送哪些数据点
    /// </summary>
    Task<IEnumerable<Channel>> GetEnabledWithMappingsAsync();

    /// <summary>新增发送通道</summary>
    Task<Channel> AddAsync(Channel channel);

    /// <summary>更新通道信息</summary>
    Task UpdateAsync(Channel channel);

    /// <summary>在同一 SQLite 事务中保存通道配置和待应用记录。</summary>
    Task<ChannelConfigurationOperation> UpdateWithOperationAsync(Channel channel, string operationType,
        string? oldFingerprint, string? newFingerprint, CancellationToken cancellationToken = default);

    /// <summary>删除通道（级联删除其数据点映射关系）</summary>
    Task DeleteAsync(int id);

    /// <summary>在同一 SQLite 事务中删除通道并保留其可靠队列清理墓碑。</summary>
    Task<ChannelConfigurationOperation> DeleteWithOperationAsync(int id, string? oldFingerprint,
        CancellationToken cancellationToken = default);

    /// <summary>读取尚未完成运行时或队列应用的通道变更。</summary>
    Task<IReadOnlyList<ChannelConfigurationOperation>> GetPendingOperationsAsync(CancellationToken cancellationToken = default);

    /// <summary>按唯一操作号读取操作状态，供恢复任务和授权状态查询使用。</summary>
    Task<ChannelConfigurationOperation?> GetOperationByIdAsync(string operationId, CancellationToken cancellationToken = default);

    /// <summary>读取每个通道最新的持久操作，供页面刷新后恢复待处理状态。</summary>
    Task<IReadOnlyList<ChannelConfigurationOperation>> GetLatestOperationsAsync(CancellationToken cancellationToken = default);

    /// <summary>读取指定通道最新的持久操作，供映射页恢复待处理状态。</summary>
    Task<ChannelConfigurationOperation?> GetLatestOperationForChannelAsync(int channelId, CancellationToken cancellationToken = default);

    /// <summary>读取该通道已分配的最新持久代际，删除后仍由操作墓碑保留。</summary>
    Task<long> GetLatestOperationRevisionAsync(int channelId, CancellationToken cancellationToken = default);

    /// <summary>仅在状态和代际都未变化时执行状态迁移，终态不能被旧工作回退。</summary>
    Task<bool> TryTransitionOperationAsync(string operationId, long targetRevision, string expectedStatus,
        string status, string? failure, DateTime? nextAttemptAtUtc, DateTime? completedAtUtc,
        CancellationToken cancellationToken = default);

    /// <summary>经过应用层重新验证配置代际后，允许人工重试需要关注的操作。</summary>
    Task<bool> TryScheduleManualRetryAsync(string operationId, long targetRevision,
        CancellationToken cancellationToken = default);
}
