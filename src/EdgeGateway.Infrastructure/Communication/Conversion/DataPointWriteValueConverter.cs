// 业务说明：本通信适配模块负责点位配置、实时值、诊断与控制的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using EdgeGateway.Domain.DataPoints;

namespace EdgeGateway.Infrastructure.Communication.Conversion;
/// <summary>
/// 将控制请求中的工程值按点位数据类型转换为驱动可写入的协议值。
/// </summary>

public static class DataPointWriteValueConverter
{
    public static object Normalize(DataPoint dataPoint, object? value)
    {
        if (value == null)
            throw new InvalidOperationException("Write value cannot be null.");

        // 统一把请求体里的值转换成点位配置的数据类型
        return dataPoint.DataType switch
        {
            DataValueType.Bool => value switch
            {
                bool boolValue => boolValue,
                string stringValue when bool.TryParse(stringValue, out var parsedBool) => parsedBool,
                string stringValue when stringValue == "1" => true,
                string stringValue when stringValue == "0" => false,
                _ => throw new InvalidOperationException("Boolean writes only support true/false or 1/0.")
            },
            DataValueType.Int16 => Convert.ToInt16(value),
            DataValueType.UInt16 => Convert.ToUInt16(value),
            DataValueType.Int32 => Convert.ToInt32(value),
            DataValueType.UInt32 => Convert.ToUInt32(value),
            DataValueType.Float32 => Convert.ToSingle(value),
            DataValueType.Int64 => Convert.ToInt64(value),
            DataValueType.UInt64 => Convert.ToUInt64(value),
            DataValueType.Float64 => Convert.ToDouble(value),
            DataValueType.String => value.ToString() ?? string.Empty,
            DataValueType.Hex => ParseHex(value),
            DataValueType.Binary => ParseBinary(value),
            _ => throw new InvalidOperationException($"Unsupported write type: {dataPoint.DataType}")
        };
    }

    private static ushort ParseHex(object value)
    {
        var text = value.ToString()?.Trim() ?? string.Empty;
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            text = text[2..];

        return ushort.TryParse(text, System.Globalization.NumberStyles.AllowHexSpecifier,
            System.Globalization.CultureInfo.InvariantCulture, out var result)
            ? result
            : throw new InvalidOperationException("Hex writes must be a 16-bit hexadecimal value.");
    }

    private static ushort ParseBinary(object value)
    {
        var text = value.ToString()?.Trim() ?? string.Empty;
        if (text.Length == 0 || text.Length > 16 || text.Any(character => character is not ('0' or '1')))
            throw new InvalidOperationException("Binary writes must contain 1 to 16 binary digits.");

        return Convert.ToUInt16(text, 2);
    }

}
