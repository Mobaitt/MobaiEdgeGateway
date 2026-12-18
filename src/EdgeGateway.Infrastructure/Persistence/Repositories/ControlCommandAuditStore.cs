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

    public async Task<(bool Created, ControlCommandAudit Audit)> BeginAsync(
        ControlCommandAudit command,
        CancellationToken cancellationToken)
    {
        var created = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT OR IGNORE INTO "ControlCommandAudits"
                ("CommandId", "DeviceId", "DataPointId", "Tag", "Actor", "RequestFingerprint", "Status", "CreatedAt", "UpdatedAt")
            VALUES
                ({command.CommandId}, {command.DeviceId}, {command.DataPointId}, {command.Tag}, {command.Actor},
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
