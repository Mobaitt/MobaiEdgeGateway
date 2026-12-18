// 业务说明：一次控制响应和审计使用相同的不可变快照，明确区分请求、协议原值、工程值和真实回读证据。
using EdgeGateway.Domain.DataPoints;

namespace EdgeGateway.Application.DataPoints;

/// <summary>记录一次控制操作执行时的完整目标、回读、授权和连接证据。</summary>
public sealed record ControlExecutionResult(
    int SchemaVersion,
    string CommandId,
    int DeviceId,
    int DataPointId,
    string Tag,
    DataValueType? DataType,
    ControlValueMode? ValueMode,
    string? Unit,
    string Outcome,
    string RequestFingerprint,
    string? TargetFingerprint,
    int PolicyVersion,
    int ConnectionVersion,
    object? RequestedValue,
    object? TargetRawValue,
    string? TargetEngineeringValue,
    object? ActualRawValue,
    string? ActualEngineeringValue,
    object? DisplayValue,
    string? Quality,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ReadBackAt,
    DateTimeOffset? CompletedAt,
    string? FailureCode,
    string? FailureMessage,
    string? EvidenceStatus,
    bool IsReplay = false);
