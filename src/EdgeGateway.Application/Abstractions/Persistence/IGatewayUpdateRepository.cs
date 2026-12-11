// 业务说明：本契约模块声明网关版本发布、签名校验与远程升级所依赖的接口边界，使应用业务不直接依赖具体协议或存储实现。
using EdgeGateway.Domain.Gateways;

namespace EdgeGateway.Application.Abstractions.Persistence;
/// <summary>
/// 实现网关版本发布、签名校验与远程升级的持久化查询与更新，供应用层按业务边界访问数据。
/// </summary>

public interface IGatewayUpdateRepository
{
    Task CreateReleaseAsync(
        GatewayUpdateRelease release,
        IReadOnlyCollection<GatewayUpdateAssignment> assignments,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<GatewayUpdateAssignment>> GetAssignmentsAsync(CancellationToken cancellationToken = default);

    Task<GatewayUpdateAssignment?> GetAssignmentAsync(string gatewayId, CancellationToken cancellationToken = default);

    Task<bool> UpdateStatusAsync(
        string gatewayId,
        string releaseId,
        string status,
        string? message,
        CancellationToken cancellationToken = default);
}
