// 业务说明：本领域模块定义设备配置、运行状态与生命周期所需的实体、值对象和状态约束，为上层业务判断提供统一语义。
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Connections;
using EdgeGateway.Domain.Modbus;

namespace EdgeGateway.Domain.Devices;

/// <summary>
/// 设备实体 - 代表一个现场采集设备（如PLC、传感器等）
/// </summary>
public class Device
{
    /// <summary>主键</summary>
    public int Id { get; set; }

    /// <summary>设备名称（唯一标识，如 "车间A-PLC01"）</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>设备编码（业务编码）</summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>设备描述</summary>
    public string? Description { get; set; }

    /// <summary>通信协议类型（Modbus、OpcUA 等）</summary>
    public CollectionProtocol Protocol { get; set; }

    /// <summary>稳定的南向驱动标识；旧 Protocol 枚举继续保留用于兼容。</summary>
    public string DriverId { get; set; } = string.Empty;

    /// <summary>设备IP地址或串口号</summary>
    public string Address { get; set; } = string.Empty;

    /// <summary>通信端口（TCP时使用）</summary>
    public int? Port { get; set; }

    /// <summary>Modbus 通信方式，默认 TCP 以兼容已有设备。</summary>
    public ModbusConnectionMode ModbusMode { get; set; } = ModbusConnectionMode.Tcp;
    public int ModbusBaudRate { get; set; } = 9600;
    public int ModbusDataBits { get; set; } = 8;
    public ModbusParity ModbusParity { get; set; } = ModbusParity.None;
    public ModbusStopBits ModbusStopBits { get; set; } = ModbusStopBits.One;

    /// <summary>Shared physical connection. Nullable for simulator and legacy non-Modbus drivers.</summary>
    public int? ConnectionId { get; set; }
    public Connection? Connection { get; set; }

    /// <summary>设备是否启用</summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>采集周期（毫秒）</summary>
    public int PollingIntervalMs { get; set; } = 1000;
    public bool ReconnectEnabled { get; set; } = true;
    public int ReconnectRetryCount { get; set; } = 3;
    public int ReconnectRetryDelayMs { get; set; } = 1000;
    public int ReconnectIntervalMs { get; set; } = 5000;
    public int MaxConsecutiveReadFailures { get; set; } = 3;
    public int ReadFailureWindowSize { get; set; } = 10;
    public double ReadFailureRateThresholdPercent { get; set; } = 50;

    /// <summary>创建时间</summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>最后更新时间</summary>
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>该设备下的数据点列表（导航属性）</summary>
    public ICollection<DataPoint> DataPoints { get; set; } = new List<DataPoint>();
}
