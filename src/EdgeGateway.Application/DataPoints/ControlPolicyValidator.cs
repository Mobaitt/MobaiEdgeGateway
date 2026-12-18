// 业务说明：统一验证点位控制策略，让控制 API 和协议写入遵守配置的工程范围与回读容差。
using System.Globalization;
using EdgeGateway.Domain.DataPoints;

namespace EdgeGateway.Application.DataPoints;

/// <summary>集中处理数值点位控制范围、倍率偏移和工程值容差。</summary>
public static class ControlPolicyValidator
{
    /// <summary>校验点位允许控制且策略配置有效；数值点位必须提供明确的工程上下限。</summary>
    public static void ValidateConfiguration(DataPoint point)
    {
        if (!point.IsControllable)
            throw new InvalidOperationException("该点位未启用控制权限。");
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
        try
        {
            _ = ControlNumericConverter.ParseFiniteDouble(point.Scale, "倍率");
            _ = ControlNumericConverter.ParseFiniteDouble(point.Offset, "偏移");
        }
        catch (FormatException exception)
        {
            throw new InvalidOperationException(exception.Message, exception);
        }
        if (point.ControlTolerance is { Length: > 0 } &&
            (!TryParse(point.ControlTolerance, out var tolerance) || tolerance < 0))
            throw new InvalidOperationException("控制回读容差必须是大于或等于零的有限数值。");
    }

    /// <summary>把已归一化的原始值转换为精确十进制工程值。</summary>
    public static decimal ToEngineeringValue(DataPoint point, object rawValue) =>
        ControlNumericConverter.ToEngineeringValue(point, rawValue);

    /// <summary>确认工程值在管理员配置的范围内，返回转换后的工程值供审计使用。</summary>
    public static decimal? ValidateTarget(DataPoint point, object rawValue)
    {
        ValidateConfiguration(point);
        if (!IsNumeric(point.DataType))
            return null;

        var engineeringValue = ToEngineeringValue(point, rawValue);
        var minimum = ControlNumericConverter.ParseDecimal(point.ControlMin!);
        var maximum = ControlNumericConverter.ParseDecimal(point.ControlMax!);
        if (engineeringValue < minimum || engineeringValue > maximum)
            throw new InvalidOperationException($"控制工程值 {engineeringValue.ToString(CultureInfo.InvariantCulture)} 超出允许范围 [{point.ControlMin}, {point.ControlMax}]。");
        return engineeringValue;
    }

    /// <summary>按工程单位计算回读偏差，不把容差混入目标范围判定。</summary>
    public static bool IsWithinTolerance(DataPoint point, object expectedRaw, object actualRaw)
    {
        var tolerance = string.IsNullOrWhiteSpace(point.ControlTolerance)
            ? decimal.Zero
            : ControlNumericConverter.ParseDecimal(point.ControlTolerance);
        var minimum = IsNumeric(point.DataType) && TryParse(point.ControlMin, out var min) ? min : (decimal?)null;
        var maximum = IsNumeric(point.DataType) && TryParse(point.ControlMax, out var max) ? max : (decimal?)null;
        return ControlNumericConverter.IsWithinTolerance(point, expectedRaw, actualRaw, tolerance, minimum, maximum);
    }

    /// <summary>判断点位类型是否具有线性数值工程语义。</summary>
    public static bool IsNumeric(DataValueType type) => ControlNumericConverter.IsNumeric(type);

    private static bool TryParse(string? text, out decimal value)
    {
        try
        {
            value = ControlNumericConverter.ParseDecimal(text ?? string.Empty);
            return true;
        }
        catch (FormatException)
        {
            value = default;
            return false;
        }
    }
}
