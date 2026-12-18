// 业务说明：声明控制命令审计的原子登记、状态更新与读取能力，使控制业务可在不依赖 SQLite 的情况下实现幂等。
using EdgeGateway.Domain.DataPoints;

namespace EdgeGateway.Application.Abstractions.Persistence;

/// <summary>控制日志列表记录及当前设备、点位的中文名称快照。</summary>
public sealed record ControlCommandAuditListItem(
    ControlCommandAudit Audit,
    string? DeviceName,
    string? DataPointName);

/// <summary>持久化控制请求并为重复命令提供原子去重边界。</summary>
public interface IControlCommandAuditStore
{
    /// <summary>查询已登记命令，以便 Tag 被修改后仍能安全处理同一命令的重试。</summary>
    Task<ControlCommandAudit?> GetByIdAsync(string commandId, CancellationToken cancellationToken);

    /// <summary>只读取指定网关的命令状态，避免共享审计库时跨网关枚举记录。</summary>
    Task<ControlCommandAudit?> GetForStatusAsync(string gatewayId, string commandId, CancellationToken cancellationToken);

    /// <summary>按网关、操作者及点位条件分页查询控制操作审计。</summary>
    Task<(IReadOnlyList<ControlCommandAuditListItem> Items, int Total)> GetPagedForGatewayAsync(
        string gatewayId,
        string? actor,
        int? deviceId,
        int? dataPointId,
        string? status,
        int page,
        int pageSize,
        CancellationToken cancellationToken);

    /// <summary>插入新命令；命令编号已存在时返回现有记录而不覆盖。</summary>
    Task<(bool Created, ControlCommandAudit Audit)> BeginAsync(ControlCommandAudit command, CancellationToken cancellationToken);

    /// <summary>在命令仍存在时原子更新实际配置、结果和业务状态。</summary>
    Task UpdateAsync(
        string commandId,
        string status,
        string tag,
        string? targetFingerprint,
        string? targetValueJson,
        string? resultValueJson,
        string? failureCode,
        string? failureMessage,
        CancellationToken cancellationToken);
}
