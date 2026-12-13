// 业务说明：统一控制请求的原始协议值校验，所有拒绝条件在建立设备通信前执行，避免无效目标值到达驱动。
using System.Globalization;
using System.Text.Json;
using EdgeGateway.Domain.DataPoints;

namespace EdgeGateway.Application.DataPoints;

/// <summary>区分点位原始协议值和按倍率偏移换算的工程值。</summary>
public enum ControlValueMode
{
    /// <summary>与协议寄存器一致的原始值；旧版 API 请求默认采用此模式。</summary>
    Raw,
    /// <summary>经过点位倍率和偏移换算的业务工程值。</summary>
    Engineering
}

/// <summary>把外部控制值严格转换为点位定义的原始数据类型。</summary>
public static class ControlValueNormalizer
{
    private const int MaximumStringCharacters = 256;

    /// <summary>按点位类型转换控制值；不接受静默舍入、溢出或非有限浮点数。</summary>
    public static object Normalize(DataPoint point, object? value, ControlValueMode mode = ControlValueMode.Raw)
    {
        if (value is null)
            throw new InvalidOperationException("控制值不能为空。");

        value = UnwrapJsonValue(value);
        if (!Enum.IsDefined(mode))
            throw new InvalidOperationException("控制值模式无效。");

        if (mode == ControlValueMode.Engineering)
        {
            if (!ControlPolicyValidator.IsNumeric(point.DataType))
                throw new InvalidOperationException("Bool、String、Hex 和 Binary 点位只接受 Raw 原始值模式。");
            return NormalizeEngineeringValue(point, value);
        }

        try
        {
            return point.DataType switch
            {
                DataValueType.Bool => NormalizeBoolean(value),
                DataValueType.Int16 => checked((short)ToIntegralDecimal(value)),
                DataValueType.UInt16 => checked((ushort)ToIntegralDecimal(value)),
                DataValueType.Int32 => checked((int)ToIntegralDecimal(value)),
                DataValueType.UInt32 => checked((uint)ToIntegralDecimal(value)),
                DataValueType.Int64 => checked((long)ToIntegralDecimal(value)),
                DataValueType.UInt64 => checked((ulong)ToIntegralDecimal(value)),
                DataValueType.Float32 => NormalizeFloat32(value),
                DataValueType.Float64 => NormalizeFloat64(value),
                DataValueType.String => NormalizeString(point, value),
                DataValueType.Hex => ParseHex(value),
                DataValueType.Binary => ParseBinary(value),
                _ => throw new InvalidOperationException($"不支持数据类型 {point.DataType} 的写入。")
            };
        }
        catch (OverflowException)
        {
            throw new InvalidOperationException("控制值超出点位数据类型可表示的范围。");
        }
        catch (FormatException)
        {
            throw new InvalidOperationException("控制值格式与点位数据类型不匹配。");
        }
    }

    /// <summary>按精确十进制倍率和偏移将工程目标反算为协议原始值。</summary>
    private static object NormalizeEngineeringValue(DataPoint point, object value)
    {
        var scale = ToFiniteDecimal(point.Scale, "倍率");
        var offset = ToFiniteDecimal(point.Offset, "偏移");
        if (scale == decimal.Zero)
            throw new InvalidOperationException("工程值控制要求倍率不能为零。");
        decimal engineeringValue;
        try
        {
            engineeringValue = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
            var raw = checked((engineeringValue - offset) / scale);
            return point.DataType switch
            {
                DataValueType.Int16 => checked((short)ToIntegralDecimal(raw)),
                DataValueType.UInt16 => checked((ushort)ToIntegralDecimal(raw)),
                DataValueType.Int32 => checked((int)ToIntegralDecimal(raw)),
                DataValueType.UInt32 => checked((uint)ToIntegralDecimal(raw)),
                DataValueType.Int64 => checked((long)ToIntegralDecimal(raw)),
                DataValueType.UInt64 => checked((ulong)ToIntegralDecimal(raw)),
                DataValueType.Float32 => NormalizeFloat32(raw),
                DataValueType.Float64 => NormalizeFloat64(raw),
                _ => throw new InvalidOperationException($"不支持数据类型 {point.DataType} 的工程值控制。")
            };
        }
        catch (OverflowException exception)
        {
            throw new InvalidOperationException("工程控制值不能被点位类型精确表示。", exception);
        }
        catch (FormatException exception)
        {
            throw new InvalidOperationException("工程控制值必须是有效数值。", exception);
        }
    }

    private static decimal ToFiniteDecimal(double value, string name)
    {
        if (!double.IsFinite(value) || !decimal.TryParse(value.ToString("R", CultureInfo.InvariantCulture),
                NumberStyles.Float, CultureInfo.InvariantCulture, out var result))
            throw new InvalidOperationException($"点位{name}超出支持的精确十进制范围。");
        return result;
    }

    private static object UnwrapJsonValue(object value) => value is JsonElement element
        ? element.ValueKind switch
        {
            JsonValueKind.Number => element.GetRawText(),
            JsonValueKind.String => element.GetString() ?? string.Empty,
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new InvalidOperationException("控制值必须是数字、字符串或布尔值。")
        }
        : value;

    private static decimal ToIntegralDecimal(object value)
    {
        var number = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
        if (decimal.Truncate(number) != number)
            throw new InvalidOperationException("整数点位不接受带小数的控制值。");
        return number;
    }

    private static bool NormalizeBoolean(object value) => value switch
    {
        bool boolean => boolean,
        string text when bool.TryParse(text, out var parsed) => parsed,
        string text when text == "1" => true,
        string text when text == "0" => false,
        _ => throw new InvalidOperationException("布尔点位只接受 true、false、1 或 0。")
    };

    private static float NormalizeFloat32(object value)
    {
        var result = Convert.ToSingle(value, CultureInfo.InvariantCulture);
        return float.IsFinite(result) ? result : throw new InvalidOperationException("Float32 控制值必须是有限数值。");
    }

    private static double NormalizeFloat64(object value)
    {
        var result = Convert.ToDouble(value, CultureInfo.InvariantCulture);
        return double.IsFinite(result) ? result : throw new InvalidOperationException("Float64 控制值必须是有限数值。");
    }

    private static string NormalizeString(DataPoint point, object value)
    {
        var result = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        var maximumBytes = Math.Min(MaximumStringCharacters, point.RegisterLength * 2);
        if (result.Length == 0 || result.Length > maximumBytes)
            throw new InvalidOperationException($"字符串控制值长度必须为 1 到 {maximumBytes} 个字符。");
        return result;
    }

    private static ushort ParseHex(object value)
    {
        if (value is ushort register)
            return register;
        var text = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            text = text[2..];
        return ushort.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : throw new InvalidOperationException("Hex 控制值必须是有效的 16 位十六进制数。");
    }

    private static ushort ParseBinary(object value)
    {
        if (value is ushort register)
            return register;
        var text = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;
        if (text.Length is < 1 or > 16 || text.Any(character => character is not ('0' or '1')))
            throw new InvalidOperationException("Binary 控制值必须由 1 到 16 位 0 或 1 组成。");
        return Convert.ToUInt16(text, 2);
    }
}
