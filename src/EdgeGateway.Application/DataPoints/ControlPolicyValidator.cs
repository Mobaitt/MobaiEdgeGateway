// 业务说明：统一验证点位控制策略，让 API、回读确认和协议写入遵守同一组已确认的工程范围。
using System.Globalization;
using EdgeGateway.Domain.DataPoints;

namespace EdgeGateway.Application.DataPoints;

/// <summary>集中处理数值点位控制范围、倍率偏移和工程值容差。</summary>
public static class ControlPolicyValidator
{
    /// <summary>校验点位已配置并确认适用策略；数值点位必须提供明确的工程上下限。</summary>
    public static void ValidateConfiguration(DataPoint point)
    {
        if (!point.IsControllable)
            throw new InvalidOperationException("该点位未启用控制权限。");
        if (!point.ControlPolicyConfirmed)
            throw new InvalidOperationException("该点位的控制策略尚未由管理员配置并确认，当前禁止下发控制命令。");

        if (!IsNumeric(point.DataType))
        {
            if (!string.IsNullOrWhiteSpace(point.ControlMin) || !string.IsNullOrWhiteSpace(point.ControlMax) ||
                !string.IsNullOrWhiteSpace(point.ControlTolerance))
                throw new InvalidOperationException("布尔、字符串、十六进制和二进制点位不适用数值控制范围或容差。");
            return;
        }

        if (!TryParse(point.ControlMin, out var minimum) || !TryParse(point.ControlMax, out var maximum))
            throw new InvalidOperationException("数值点位必须配置有效的工程值下限和上限。");
        if (minimum > maximum)
            throw new InvalidOperationException("控制工程值下限不能大于上限。");
        if (!double.IsFinite(point.Scale) || !double.IsFinite(point.Offset) || point.Scale == 0)
            throw new InvalidOperationException("数值点位的倍率必须是有限非零数，偏移必须是有限数。");
        if (point.ControlTolerance is { Length: > 0 } &&
            (!TryParse(point.ControlTolerance, out var tolerance) || tolerance < 0))
            throw new InvalidOperationException("控制回读容差必须是大于或等于零的有限数值。");
    }

    /// <summary>把已归一化的原始值转换为精确十进制工程值。</summary>
    public static decimal ToEngineeringValue(DataPoint point, object rawValue)
    {
        var scale = ToDecimal(point.Scale);
        var offset = ToDecimal(point.Offset);
        return checked(ToDecimal(rawValue) * scale + offset);
    }

    /// <summary>确认工程值在管理员配置的范围内，返回转换后的工程值供审计使用。</summary>
    public static decimal? ValidateTarget(DataPoint point, object rawValue)
    {
        ValidateConfiguration(point);
        if (!IsNumeric(point.DataType))
            return null;

        var engineeringValue = ToEngineeringValue(point, rawValue);
        var minimum = decimal.Parse(point.ControlMin!, NumberStyles.Float, CultureInfo.InvariantCulture);
        var maximum = decimal.Parse(point.ControlMax!, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (engineeringValue < minimum || engineeringValue > maximum)
            throw new InvalidOperationException($"控制工程值 {engineeringValue.ToString(CultureInfo.InvariantCulture)} 超出允许范围 [{point.ControlMin}, {point.ControlMax}]。");
        return engineeringValue;
    }

    /// <summary>按工程单位计算回读偏差，不把容差混入目标范围判定。</summary>
    public static bool IsWithinTolerance(DataPoint point, object expectedRaw, object actualRaw)
    {
        if (!IsNumeric(point.DataType))
            return Equals(expectedRaw, actualRaw);

        var expected = ToEngineeringValue(point, expectedRaw);
        var actual = ToEngineeringValue(point, actualRaw);
        var tolerance = string.IsNullOrWhiteSpace(point.ControlTolerance)
            ? decimal.Zero
            : decimal.Parse(point.ControlTolerance, NumberStyles.Float, CultureInfo.InvariantCulture);
        return Math.Abs(checked(actual - expected)) <= tolerance;
    }

    /// <summary>判断点位类型是否具有线性数值工程语义。</summary>
    public static bool IsNumeric(DataValueType type) => type is
        DataValueType.Int16 or DataValueType.UInt16 or DataValueType.Int32 or DataValueType.UInt32 or
        DataValueType.Int64 or DataValueType.UInt64 or DataValueType.Float32 or DataValueType.Float64;

    private static bool TryParse(string? text, out decimal value) =>
        decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private static decimal ToDecimal(object value)
    {
        try
        {
            return Convert.ToDecimal(value, CultureInfo.InvariantCulture);
        }
        catch (Exception exception) when (exception is FormatException or InvalidCastException or OverflowException)
        {
            throw new InvalidOperationException("控制策略的工程转换超出支持的精确十进制范围。", exception);
        }
    }
}
