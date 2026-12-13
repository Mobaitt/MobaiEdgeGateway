// 业务说明：本领域模块定义点位配置、实时值、诊断与控制所需的实体、值对象和状态约束，为上层业务判断提供统一语义。
using EdgeGateway.Domain.Channels;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Modbus;

namespace EdgeGateway.Domain.DataPoints;

/// <summary>
/// 数据点实体 - 代表设备上的一个采集点（如寄存器地址、OPC节点等）
/// </summary>
public class DataPoint
{
    /// <summary>主键</summary>
    public int Id { get; set; }

    /// <summary>所属设备ID（外键）</summary>
    public int DeviceId { get; set; }

    /// <summary>数据点名称（如 "温度"、"压力"）</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>数据点标签（唯一Tag，如 "Device01.Temperature"）</summary>
    public string Tag { get; set; } = string.Empty;

    /// <summary>数据点描述</summary>
    public string? Description { get; set; }

    /// <summary>数据地址（Modbus 完整引用地址，如 40001；或其他协议的节点地址）</summary>
    public string Address { get; set; } = string.Empty;

    /// <summary>数据类型（Int16、Float、Bool等）</summary>
    public DataValueType DataType { get; set; }

    /// <summary>工程量单位（如 "℃"、"MPa"）</summary>
    public double Scale { get; set; } = 1;
    public double Offset { get; set; }

    public string? Unit { get; set; }

    /// <summary>Modbus 从站地址（仅 Modbus 协议使用，默认 1）</summary>
    public byte? ModbusSlaveId { get; set; } = 1;

    /// <summary>Modbus 字节顺序（16、32、64 位数值）</summary>
    public ModbusByteOrder? ModbusByteOrder { get; set; }

    /// <summary>寄存器长度（1=16 位，2=32 位，4=64 位）</summary>
    public byte RegisterLength { get; set; } = 1;

    /// <summary>是否启用采集</summary>
    public bool IsEnabled { get; set; } = true;

    public bool IsControllable { get; set; }

    /// <summary>管理员确认的业务控制策略；历史点位迁移后默认为未确认，控制入口据此拒绝下发。</summary>
    public bool ControlPolicyConfirmed { get; set; }

    /// <summary>控制策略版本；策略内容改变时递增，供审计与排队控制许可识别配置变化。</summary>
    public int ControlPolicyVersion { get; set; }

    /// <summary>允许写入的工程值下限，以文本保存以避免数据库浮点格式损失精度。</summary>
    public string? ControlMin { get; set; }

    /// <summary>允许写入的工程值上限，以文本保存以避免数据库浮点格式损失精度。</summary>
    public string? ControlMax { get; set; }

    /// <summary>回读确认的工程值绝对容差；空值表示数值点位按零容差比较。</summary>
    public string? ControlTolerance { get; set; }

    /// <summary>创建时间</summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>所属设备（导航属性）</summary>
    public Device? Device { get; set; }

    /// <summary>该数据点与发送通道的映射关系</summary>
    public ICollection<ChannelDataPointMapping> ChannelMappings { get; set; } = new List<ChannelDataPointMapping>();
}
