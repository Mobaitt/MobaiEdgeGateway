// 业务说明：本 Web API 模块处理点位配置、实时值、诊断与控制的 HTTP 边界，校验请求和访问权限后调用应用业务并返回稳定契约。
using EdgeGateway.Domain.Modbus;
namespace EdgeGateway.WebApi.Contracts.DataPoints;

/// <summary>数据点详情响应</summary>
public class DataPointResponse
{
    public int Id { get; set; }
    public int DeviceId { get; set; }

    /// <summary>所属设备名称（冗余字段，方便前端展示）</summary>
    public string DeviceName { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary>全局唯一 Tag 标识，如 "Device01.Temperature"</summary>
    public string Tag { get; set; } = string.Empty;

    public string? Description { get; set; }
    public string Address { get; set; } = string.Empty;

    /// <summary>数据类型名称（字符串，如 "Float"）</summary>
    public string DataType { get; set; } = string.Empty;

    /// <summary>数据类型枚举值（数字）</summary>
    public int DataTypeValue { get; set; }

    /// <summary>工程量单位（如 "℃"、"MPa"）</summary>
    public double Scale { get; set; } = 1;
    public double Offset { get; set; }

    public string? Unit { get; set; }

    public bool IsEnabled { get; set; }
    public bool IsControllable { get; set; }
    public int ControlPolicyVersion { get; set; }
    public string? ControlMin { get; set; }
    public string? ControlMax { get; set; }
    public string? ControlTolerance { get; set; }
    public DateTime CreatedAt { get; set; }

    // Modbus 配置字段
    public byte? ModbusSlaveId { get; set; }
    public byte? ModbusByteOrder { get; set; }
    public byte RegisterLength { get; set; }
}

/// <summary>数据点实时数据响应</summary>
public class DataPointRealtimeResponse
{
    public int DataPointId { get; set; }

    /// <summary>控制命令稳定编号；普通实时采样响应为空。</summary>
    public string? CommandId { get; set; }
    
    /// <summary>数据点 Tag 标识，用于前端匹配</summary>
    public string Tag { get; set; } = string.Empty;
    
    public object? Value { get; set; }
    /// <summary>大整数使用精确文本，供浏览器展示时避免 JavaScript Number 精度损失。</summary>
    public string? ExactValue { get; set; }
    /// <summary>控制接口专用字段，普通采集响应保持为空。</summary>
    public string? ValueMode { get; set; }
    public object? RequestedValue { get; set; }
    public object? TargetRawValue { get; set; }
    public string? TargetEngineeringValue { get; set; }
    public object? ActualRawValue { get; set; }
    public string? ActualEngineeringValue { get; set; }
    public int? PolicyVersion { get; set; }
    public int? ConnectionVersion { get; set; }
    public string? RequestFingerprint { get; set; }
    public string? TargetFingerprint { get; set; }
    public string? EvidenceStatus { get; set; }
    public bool IsReplay { get; set; }
    public DateTimeOffset? ReadBackAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? Unit { get; set; }
    public string? Outcome { get; set; }
    public string Quality { get; set; } = string.Empty;
    public string? ErrorMessage { get; set; }
    public DateTime Timestamp { get; set; }
}

/// <summary>只读控制命令审计查询结果，不触发设备连接或状态变更。</summary>
public sealed record ControlCommandStatusResponse(
    string CommandId,
    string GatewayId,
    int DeviceId,
    int DataPointId,
    string Tag,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    System.Text.Json.JsonElement? TargetValue,
    System.Text.Json.JsonElement? Result,
    string EvidenceStatus,
    string? FailureCode,
    string? FailureMessage);
