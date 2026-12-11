// 业务说明：本领域模块定义点位配置、实时值、诊断与控制所需的实体、值对象和状态约束，为上层业务判断提供统一语义。
namespace EdgeGateway.Domain.DataPoints;

/// <summary>
/// 数据点值类型枚举 - 标识采集到的原始值的数据类型
/// </summary>
public enum DataValueType
{
    Bool   = 1,
    Int16  = 2,
    UInt16 = 3,
    Int32  = 4,
    UInt32 = 5,
    Float32 = 6,
    Int64  = 7,
    UInt64 = 8,
    Float64 = 9,
    String = 10,
    /// <summary>16 位无符号寄存器，以十六进制字符串展示。</summary>
    Hex = 11,
    /// <summary>16 位无符号寄存器，以二进制字符串展示。</summary>
    Binary = 12,
    // 接受旧版点表和规则 JSON 的名称，持久化编号保持不变。
    Float = Float32,
    Double = Float64
}
/// <summary>
/// 描述点位配置、实时值、诊断与控制中的业务实体或状态，并集中表达其领域约束。
/// </summary>

public static class DataValueTypeLabels
{
    /// <summary>
    /// 将点位数据类型转换为前端和诊断页面使用的稳定显示名称。
    /// </summary>
    public static string GetLabel(this DataValueType type) => type switch
    {
        DataValueType.Float32 => "Float32",
        DataValueType.Float64 => "Float64",
        _ => type.ToString()
    };
}
