using EdgeGateway.Domain.Gateways;

namespace EdgeGateway.Application.Abstractions.Persistence;

public interface IManagedGatewayRepository
{
    Task UpsertHeartbeatAsync(ManagedGateway gateway, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ManagedGateway>> GetAllAsync(CancellationToken cancellationToken = default);
}
