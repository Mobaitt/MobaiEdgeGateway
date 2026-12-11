// 业务说明：本领域模块定义设备配置、运行状态与生命周期所需的实体、值对象和状态约束，为上层业务判断提供统一语义。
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
