using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Domain.Gateways;
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EdgeGateway.Infrastructure.Persistence.Repositories;

public sealed class ManagedGatewayRepository(GatewayDbContext db) : IManagedGatewayRepository
{
    public async Task UpsertHeartbeatAsync(ManagedGateway gateway, CancellationToken cancellationToken = default)
    {
        var existing = await db.ManagedGateways
            .FirstOrDefaultAsync(item => item.GatewayId == gateway.GatewayId, cancellationToken)
            .ConfigureAwait(false);

        if (existing is null)
        {
            db.ManagedGateways.Add(gateway);
        }
        else
        {
            existing.Name = gateway.Name;
            existing.Version = gateway.Version;
            existing.LastHeartbeatAt = gateway.LastHeartbeatAt;
            existing.TotalDevices = gateway.TotalDevices;
            existing.EnabledDevices = gateway.EnabledDevices;
            existing.TotalChannels = gateway.TotalChannels;
            existing.EnabledChannels = gateway.EnabledChannels;
            existing.TotalDataPoints = gateway.TotalDataPoints;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ManagedGateway>> GetAllAsync(CancellationToken cancellationToken = default) =>
        await db.ManagedGateways.AsNoTracking()
            .OrderByDescending(item => item.LastHeartbeatAt)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
}
