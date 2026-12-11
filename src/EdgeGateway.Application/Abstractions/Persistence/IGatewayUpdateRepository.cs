using EdgeGateway.Domain.Gateways;

namespace EdgeGateway.Application.Abstractions.Persistence;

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
