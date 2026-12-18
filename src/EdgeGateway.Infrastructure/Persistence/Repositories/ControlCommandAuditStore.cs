// 业务说明：使用 SQLite 唯一键原子占有命令编号，防止并发重复请求把同一物理写入下发多次。
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EdgeGateway.Infrastructure.Persistence.Repositories;

/// <summary>在配置数据库中保存控制命令审计，并通过唯一命令编号建立幂等边界。</summary>
public sealed class ControlCommandAuditStore(GatewayDbContext db) : IControlCommandAuditStore
{
    public Task<ControlCommandAudit?> GetByIdAsync(string commandId, CancellationToken cancellationToken) =>
        db.ControlCommandAudits.AsNoTracking()
            .SingleOrDefaultAsync(item => item.CommandId == commandId, cancellationToken);

    public Task<ControlCommandAudit?> GetForStatusAsync(string gatewayId, string commandId, CancellationToken cancellationToken) =>
        db.ControlCommandAudits.AsNoTracking()
            .SingleOrDefaultAsync(item => item.GatewayId == gatewayId && item.CommandId == commandId, cancellationToken);

    public async Task<(IReadOnlyList<ControlCommandAuditListItem> Items, int Total)> GetPagedForGatewayAsync(
        string gatewayId,
        string? actor,
        int? deviceId,
        int? dataPointId,
        string? status,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var query = db.ControlCommandAudits.AsNoTracking()
            .Where(item => item.GatewayId == gatewayId);
        if (!string.IsNullOrWhiteSpace(actor)) query = query.Where(item => item.Actor == actor);
        if (deviceId.HasValue) query = query.Where(item => item.DeviceId == deviceId.Value);
        if (dataPointId.HasValue) query = query.Where(item => item.DataPointId == dataPointId.Value);
        if (!string.IsNullOrWhiteSpace(status)) query = query.Where(item => item.Status == status);

        var total = await query.CountAsync(cancellationToken);
        var items = await (
            from audit in query
            join device in db.Devices.AsNoTracking() on audit.DeviceId equals device.Id into devices
            from device in devices.DefaultIfEmpty()
            join point in db.DataPoints.AsNoTracking()
                on new { audit.DataPointId, audit.DeviceId }
                equals new { DataPointId = point.Id, point.DeviceId } into points
            from point in points.DefaultIfEmpty()
            orderby audit.CreatedAt descending, audit.CommandId descending
            select new ControlCommandAuditListItem(audit, device == null ? null : device.Name, point == null ? null : point.Name))
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);
        return (items, total);
    }

    public async Task<(bool Created, ControlCommandAudit Audit)> BeginAsync(
        ControlCommandAudit command,
        CancellationToken cancellationToken)
    {
        var created = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT OR IGNORE INTO "ControlCommandAudits"
                ("CommandId", "GatewayId", "DeviceId", "DataPointId", "Tag", "Actor", "RequestFingerprint", "Status", "CreatedAt", "UpdatedAt")
            VALUES
                ({command.CommandId}, {command.GatewayId}, {command.DeviceId}, {command.DataPointId}, {command.Tag}, {command.Actor},
                 {command.RequestFingerprint}, {command.Status}, {command.CreatedAt}, {command.UpdatedAt})
            """,
            cancellationToken);

        var audit = await db.ControlCommandAudits.AsNoTracking()
            .SingleOrDefaultAsync(item => item.CommandId == command.CommandId, cancellationToken)
            ?? throw new InvalidOperationException("控制命令审计登记后无法读取记录。");
        return (created == 1, audit);
    }

    public async Task UpdateAsync(
        string commandId,
        string status,
        string tag,
        string? targetFingerprint,
        string? targetValueJson,
        string? resultValueJson,
        string? failureCode,
        string? failureMessage,
        CancellationToken cancellationToken)
    {
        if (status is not ("Writing" or "Confirmed" or "Mismatch" or "Unknown" or "Rejected"))
            throw new ArgumentOutOfRangeException(nameof(status), status, "控制审计状态无效。");
        var updated = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "ControlCommandAudits"
            SET "Status" = {status},
                "Tag" = CASE WHEN {tag} = '' THEN "Tag" ELSE {tag} END,
                "TargetFingerprint" = COALESCE({targetFingerprint}, "TargetFingerprint"),
                "TargetValueJson" = COALESCE({targetValueJson}, "TargetValueJson"),
                "ResultValueJson" = COALESCE({resultValueJson}, "ResultValueJson"),
                "FailureCode" = {failureCode},
                "FailureMessage" = {failureMessage},
                "UpdatedAt" = {DateTime.UtcNow}
            WHERE "CommandId" = {commandId} AND "Status" = 'Writing'
            """,
            cancellationToken);

        if (updated != 1)
            throw new InvalidOperationException("控制命令审计记录不存在或已被删除。");
    }
}
