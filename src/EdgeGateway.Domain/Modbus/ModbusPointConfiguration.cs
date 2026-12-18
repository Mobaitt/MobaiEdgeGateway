// 业务说明：本领域模块定义Modbus 点位地址、寄存器读写与设备连接所需的实体、值对象和状态约束，为上层业务判断提供统一语义。
using EdgeGateway.Domain.DataPoints;
using System.Globalization;

namespace EdgeGateway.Domain.Modbus;
/// <summary>
/// 声明Modbus 点位地址、寄存器读写与设备连接运行所需的配置项，并集中表达默认值及其业务用途。
/// </summary>

public static class ModbusPointConfiguration
{
    /// <summary>
    /// 校验 Modbus 点位地址、读写权限和解析参数，并规范化寄存器长度及字节序。
    /// </summary>
    public static string? Normalize(DataPoint point)
    {
        ModbusAddress parsed;
        try { parsed = ModbusAddress.Parse(point.Address); }
        catch (FormatException ex) { return ex.Message; }
        // 先在局部变量中校验最终协议配置，失败时不得把半规范化字段写回跟踪实体。
        var dataType = parsed.BitIndex.HasValue ? DataValueType.Bool : point.DataType;
        if (!double.IsFinite(point.Scale) || !double.IsFinite(point.Offset)) return "倍率和偏移须为有限数值";
        if (dataType is not (DataValueType.Bool or DataValueType.Int16 or DataValueType.UInt16 or DataValueType.Int32 or DataValueType.UInt32 or DataValueType.Float32 or DataValueType.Float64))
            return "Modbus 数据类型须为 Bool、Int16、UInt16、Int32、UInt32、Float32 或 Float64";
        if (dataType == DataValueType.Bool && (point.Scale != 1 || point.Offset != 0))
            return "Bool 的倍率须为 1，偏移须为 0";
        var registerLength = (byte)(dataType switch
        {
            DataValueType.Int32 or DataValueType.UInt32 or DataValueType.Float32 => 2,
            DataValueType.Int64 or DataValueType.UInt64 or DataValueType.Float64 => 4,
            _ => 1
        });
        if (point.ModbusSlaveId is < 1 or > 247) return "Invalid Modbus slave ID";
        var byteOrder = point.ModbusByteOrder;
        if (parsed.FunctionCode is 1 or 2)
            byteOrder = null;
        else
        {
            byteOrder ??= ModbusByteOrder.ABCD;
            if (!Enum.IsDefined(byteOrder.Value) || (registerLength == 1 && byteOrder is not (ModbusByteOrder.ABCD or ModbusByteOrder.BADC)))
                return registerLength == 1 ? "16 位寄存器的字节序须为 AB 或 BA" : "Invalid byte order";
        }
        if (parsed.FunctionCode is 1 or 2 && dataType != DataValueType.Bool)
            return "Coils and discrete inputs require Boolean data";
        if (point.IsControllable && parsed.IsReadOnly) return "输入数据区为只读，不能允许控制";
        if (point.IsControllable && dataType == DataValueType.Bool && parsed.FunctionCode == 3 && !parsed.BitIndex.HasValue)
            return "整寄存器 Bool 仅支持读取；控制请使用设备支持的线圈、寄存器位或经确认的数值点位。";
        if (parsed.Offset + registerLength > 65536) return "Register range exceeds Modbus address space";

        point.DataType = dataType;
        point.Address = parsed.ToString();
        point.RegisterLength = registerLength;
        point.ModbusByteOrder = byteOrder;
        return null;
    }

    /// <summary>
    /// 按点位倍率和偏移将协议原值转换为业务工程值，并过滤非有限数值。
    /// </summary>
    public static object? ApplyTransform(DataPoint point, object? value)
    {
        if (value is double doubleValue && !double.IsFinite(doubleValue) || value is float floatValue && !float.IsFinite(floatValue)) return null;
        if (value == null || value is bool or string || (point.Scale == 1 && point.Offset == 0)) return value;
        var result = Convert.ToDouble(value, CultureInfo.InvariantCulture) * point.Scale + point.Offset;
        return double.IsFinite(result) ? result : null;
    }
}
