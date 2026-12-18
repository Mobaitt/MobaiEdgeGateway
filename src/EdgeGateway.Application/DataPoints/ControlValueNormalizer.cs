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
            return ControlNumericConverter.NormalizeEngineeringValue(point, NumericText(value));
        }

        try
        {
            return point.DataType switch
            {
                DataValueType.Bool => NormalizeBoolean(value),
                DataValueType.Int16 => (object)checked((short)ControlNumericConverter.ParseInteger(NumericText(value))),
                DataValueType.UInt16 => (object)checked((ushort)ControlNumericConverter.ParseInteger(NumericText(value))),
                DataValueType.Int32 => (object)checked((int)ControlNumericConverter.ParseInteger(NumericText(value))),
                DataValueType.UInt32 => (object)checked((uint)ControlNumericConverter.ParseInteger(NumericText(value))),
                DataValueType.Int64 => (object)checked((long)ControlNumericConverter.ParseInteger(NumericText(value))),
                DataValueType.UInt64 => (object)checked((ulong)ControlNumericConverter.ParseInteger(NumericText(value))),
                DataValueType.Float32 => (object)NormalizeFloat32(value),
                DataValueType.Float64 => (object)NormalizeFloat64(value),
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

    private static string NumericText(object value) => value switch
    {
        string text => text,
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture) ?? string.Empty,
        _ => throw new InvalidOperationException("控制值必须是十进制数值文本。")
    };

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
        return ControlNumericConverter.QuantizeFloat32(NumericText(value));
    }

    private static double NormalizeFloat64(object value)
    {
        return ControlNumericConverter.QuantizeFloat64(NumericText(value));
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
