// 业务说明：向管理端返回已授权的控制操作记录，便于按点位、操作者和执行状态追溯物理写入。
namespace EdgeGateway.WebApi.Contracts.DataPoints;

/// <summary>控制操作日志列表中的单条服务端审计记录。</summary>
public sealed record ControlCommandAuditLogResponse(
    string CommandId,
    string GatewayId,
    int DeviceId,
    string? DeviceName,
    int DataPointId,
    string? DataPointName,
    string Tag,
    string Actor,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    System.Text.Json.JsonElement? TargetValue,
    System.Text.Json.JsonElement? Result,
    string? FailureCode,
    string? FailureMessage);
