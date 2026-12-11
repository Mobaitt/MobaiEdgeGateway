// 业务说明：定义中心节点对边缘网关身份、心跳和运行容量的持久化读写契约。
using EdgeGateway.Domain.Gateways;

namespace EdgeGateway.Application.Abstractions.Persistence;
/// <summary>
/// 实现网关配置和可靠消息的 SQLite 持久化的持久化查询与更新，供应用层按业务边界访问数据。
/// </summary>

public interface IManagedGatewayRepository
{
    Task UpsertHeartbeatAsync(ManagedGateway gateway, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ManagedGateway>> GetAllAsync(CancellationToken cancellationToken = default);
}
