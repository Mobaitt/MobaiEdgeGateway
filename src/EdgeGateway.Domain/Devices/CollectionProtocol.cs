namespace EdgeGateway.Domain.Devices;

/// <summary>
/// 采集协议枚举；数值 3 已停用，保留其余协议的持久化编号。
/// </summary>
public enum CollectionProtocol
{
    /// <summary>
    /// 模拟采集（随机数据）
    /// </summary>
    Simulator = 0,

    /// <summary>
    /// Modbus TCP/RTU
    /// </summary>
    Modbus = 1,

    /// <summary>
    /// OPC UA
    /// </summary>
    OpcUa = 2,

    /// <summary>
    /// S7 PLC（西门子）
    /// </summary>
    S7 = 4,

    /// <summary>MQTT broker subscription.</summary>
    Mqtt = 5
}
