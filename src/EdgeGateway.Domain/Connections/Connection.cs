// 业务说明：本领域模块定义设备通信连接的配置、共享与生命周期所需的实体、值对象和状态约束，为上层业务判断提供统一语义。
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Modbus;

namespace EdgeGateway.Domain.Connections;

/// <summary>
/// 负责设备连接配置和共享生命周期相关能力，并保持网关内部接口和领域语义一致。
/// Physical transport configuration. Multiple logical devices can use one RTU connection;
/// TCP connections are shared only when devices explicitly reference the same record.
/// </summary>
public sealed class Connection
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public CollectionProtocol Protocol { get; set; } = CollectionProtocol.Modbus;
    public string DriverId { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;
    public int TimeoutMs { get; set; } = 5000;
    public int ConfigurationVersion { get; set; } = 1;
    /// <summary>Versioned protocol-specific settings. Secrets are redacted at API boundaries.</summary>
    public string ConfigurationJson { get; set; } = "{}";

    public ModbusConnectionMode ModbusMode { get; set; } = ModbusConnectionMode.Tcp;
    public string Address { get; set; } = string.Empty;
    public int? Port { get; set; }
    public int ModbusBaudRate { get; set; } = 9600;
    public int ModbusDataBits { get; set; } = 8;
    public ModbusParity ModbusParity { get; set; } = ModbusParity.None;
    public ModbusStopBits ModbusStopBits { get; set; } = ModbusStopBits.One;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public ICollection<Device> Devices { get; set; } = new List<Device>();
}
