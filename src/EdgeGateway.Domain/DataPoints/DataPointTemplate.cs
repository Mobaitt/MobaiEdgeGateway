// 业务说明：本领域模块定义点位模板的定义、应用与维护所需的实体、值对象和状态约束，为上层业务判断提供统一语义。
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Modbus;

namespace EdgeGateway.Domain.DataPoints;

/// <summary>可复用的数据点模板。</summary>
public class DataPointTemplate
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public CollectionProtocol Protocol { get; set; }
    public string PointsJson { get; set; } = "[]";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>模板中的数据点配置，不包含设备 ID 和运行时数据。</summary>
public sealed class DataPointTemplateItem
{
    public string Name { get; set; } = string.Empty;
    public string TagSuffix { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string Address { get; set; } = string.Empty;
    public DataValueType DataType { get; set; }
    public double Scale { get; set; } = 1;
    public double Offset { get; set; }

    public string? Unit { get; set; }
    public byte? ModbusSlaveId { get; set; }
    public ModbusByteOrder? ModbusByteOrder { get; set; }
    public byte RegisterLength { get; set; } = 1;
    public bool IsEnabled { get; set; } = true;
    public bool IsControllable { get; set; }
    /// <summary>模板管理员确认的控制业务策略及其工程值边界。</summary>
    public bool ControlPolicyConfirmed { get; set; }
    public int ControlPolicyVersion { get; set; }
    public string? ControlMin { get; set; }
    public string? ControlMax { get; set; }
    public string? ControlTolerance { get; set; }
}
