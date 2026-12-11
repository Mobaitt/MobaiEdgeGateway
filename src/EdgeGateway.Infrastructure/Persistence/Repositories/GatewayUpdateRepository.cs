using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Domain.Gateways;
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EdgeGateway.Infrastructure.Persistence.Repositories;

public sealed class GatewayUpdateRepository(GatewayDbContext db) : IGatewayUpdateRepository
{
    public async Task CreateReleaseAsync(
        GatewayUpdateRelease release,
        IReadOnlyCollection<GatewayUpdateAssignment> assignments,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        db.GatewayUpdateReleases.Add(release);

        foreach (var assignment in assignments)
        {
            var existing = await db.GatewayUpdateAssignments
                .FirstOrDefaultAsync(item => item.GatewayId == assignment.GatewayId, cancellationToken)
                .ConfigureAwait(false);

            if (existing is null)
            {
                db.GatewayUpdateAssignments.Add(assignment);
                continue;
            }

            existing.ReleaseId = assignment.ReleaseId;
            existing.SignedPayloadBase64 = assignment.SignedPayloadBase64;
            existing.SignatureBase64 = assignment.SignatureBase64;
            existing.Status = assignment.Status;
            existing.StatusMessage = null;
            existing.UpdatedAt = assignment.UpdatedAt;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<GatewayUpdateAssignment>> GetAssignmentsAsync(
        CancellationToken cancellationToken = default) =>
        await db.GatewayUpdateAssignments.AsNoTracking()
            .Include(assignment => assignment.Release)
            .OrderByDescending(assignment => assignment.UpdatedAt)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

    public Task<GatewayUpdateAssignment?> GetAssignmentAsync(
        string gatewayId,
        CancellationToken cancellationToken = default) =>
        db.GatewayUpdateAssignments.AsNoTracking()
            .Include(assignment => assignment.Release)
            .FirstOrDefaultAsync(assignment => assignment.GatewayId == gatewayId, cancellationToken);

    public async Task<bool> UpdateStatusAsync(
        string gatewayId,
        string releaseId,
        string status,
        string? message,
        CancellationToken cancellationToken = default)
    {
        var assignment = await db.GatewayUpdateAssignments
            .FirstOrDefaultAsync(
                item => item.GatewayId == gatewayId && item.ReleaseId == releaseId,
                cancellationToken)
            .ConfigureAwait(false);
        if (assignment is null)
            return false;

        assignment.Status = status;
        assignment.StatusMessage = message;
        assignment.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }
}
