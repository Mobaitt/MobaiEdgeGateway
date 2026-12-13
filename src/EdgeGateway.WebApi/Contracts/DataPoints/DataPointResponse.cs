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
    public string Quality { get; set; } = string.Empty;
    public string? ErrorMessage { get; set; }
    public DateTime Timestamp { get; set; }
}
