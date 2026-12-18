// 业务说明：统一控制输入、工程倍率和回读容差的数值语义，避免控制判断在类型转换时发生静默舍入。
using System.Globalization;
using System.Numerics;

namespace EdgeGateway.Domain.DataPoints;

/// <summary>为设备控制提供有界十进制解析、精确整数反算和 IEEE 754 一次量化。</summary>
public static class ControlNumericConverter
{
    private const int MaximumTextLength = 128;
    private const int MaximumSignificantDigits = 64;
    private static readonly BigInteger DecimalMaximum = (BigInteger.One << 96) - 1;

    /// <summary>把控制数值文本解析为可被 .NET decimal 精确保存的数值。</summary>
    public static decimal ParseDecimal(string text)
    {
        var value = Rational.Parse(text);
        if (!value.TryToDecimal(out var result))
            throw new FormatException("控制数值超出精确十进制支持范围或包含无法精确保存的小数位。");
        return result;
    }

    /// <summary>把配置中的 double 倍率或偏移按其 InvariantCulture 往返文本解释为有限十进制值。</summary>
    public static decimal ParseFiniteDouble(double value, string name)
    {
        if (!double.IsFinite(value))
            throw new FormatException($"{name}必须是有限数值。");
        try
        {
            return ParseDecimal(value.ToString("R", CultureInfo.InvariantCulture));
        }
        catch (FormatException exception)
        {
            throw new FormatException($"{name}超出精确十进制支持范围。", exception);
        }
    }

    /// <summary>解析精确整数，不经过浮点或有损十进制转换。</summary>
    public static BigInteger ParseInteger(string text)
    {
        var value = Rational.Parse(text);
        if (value.Denominator != BigInteger.One)
            throw new FormatException("整数点位不接受带小数的控制值。");
        return value.Numerator;
    }

    /// <summary>将十进制文本一次量化为协议 Float32。</summary>
    public static float QuantizeFloat32(string text) => Rational.Parse(text).ToSingle();

    /// <summary>将十进制文本一次量化为协议 Float64。</summary>
    public static double QuantizeFloat64(string text) => Rational.Parse(text).ToDouble();

    /// <summary>按工程单位反算点位原始类型；整数必须整除且处于类型范围内。</summary>
    public static object NormalizeEngineeringValue(DataPoint point, string text)
    {
        var requested = Rational.Parse(text);
        var scale = Rational.FromDouble(point.Scale);
        var offset = Rational.FromDouble(point.Offset);
        if (!double.IsFinite(point.Scale) || !double.IsFinite(point.Offset) || scale.Numerator.IsZero)
            throw new FormatException("倍率必须是有限非零数值，偏移必须是有限数值。");
        var raw = (requested - offset) / scale;

        return point.DataType switch
        {
            DataValueType.Int16 => (object)CheckedInteger<short>(raw, short.MinValue, short.MaxValue),
            DataValueType.UInt16 => (object)CheckedInteger<ushort>(raw, ushort.MinValue, ushort.MaxValue),
            DataValueType.Int32 => (object)CheckedInteger<int>(raw, int.MinValue, int.MaxValue),
            DataValueType.UInt32 => (object)CheckedInteger<uint>(raw, uint.MinValue, uint.MaxValue),
            DataValueType.Int64 => (object)CheckedInteger<long>(raw, long.MinValue, long.MaxValue),
            DataValueType.UInt64 => (object)CheckedInteger<ulong>(raw, ulong.MinValue, ulong.MaxValue),
            DataValueType.Float32 => (object)raw.ToSingle(),
            DataValueType.Float64 => (object)raw.ToDouble(),
            _ => throw new FormatException($"数据类型 {point.DataType} 不支持工程值控制。")
        };
    }

    /// <summary>把类型化原始值按当前有限十进制工程语义转换为工程值。</summary>
    public static decimal ToEngineeringValue(DataPoint point, object rawValue)
    {
        var raw = Rational.FromRawValue(rawValue);
        var scale = Rational.FromDouble(point.Scale);
        var offset = Rational.FromDouble(point.Offset);
        return (raw * scale + offset).ToExactDecimal();
    }

    /// <summary>根据精确类型值与工程容差确认读回，容差不得放宽管理员配置的目标范围。</summary>
    public static bool IsWithinTolerance(DataPoint point, object expectedRaw, object actualRaw, decimal tolerance,
        decimal? minimum, decimal? maximum)
    {
        if (!IsNumeric(point.DataType))
            return Equals(expectedRaw, actualRaw);

        var expected = Rational.FromRawValue(expectedRaw);
        var actual = Rational.FromRawValue(actualRaw);
        var minimumValue = minimum is null ? (Rational?)null : Rational.FromDecimal(minimum.Value);
        var maximumValue = maximum is null ? (Rational?)null : Rational.FromDecimal(maximum.Value);
        var actualEngineering = actual * Rational.FromDouble(point.Scale) + Rational.FromDouble(point.Offset);

        if (minimumValue is { } min && actualEngineering < min || maximumValue is { } max && actualEngineering > max)
            return false;

        if (tolerance == decimal.Zero)
        {
            if (IsInteger(point.DataType))
                return expected == actual;
            // IEEE +0 和 -0 均表示相同的协议数值；其他浮点回读必须匹配量化后的原值。
            return expected == actual;
        }

        var expectedEngineering = expected * Rational.FromDouble(point.Scale) + Rational.FromDouble(point.Offset);
        var permittedDifference = Rational.FromDecimal(tolerance);
        return (actualEngineering - expectedEngineering).Abs() <= permittedDifference;
    }

    /// <summary>判断类型是否采用连续数值工程语义。</summary>
    public static bool IsNumeric(DataValueType type) => type is
        DataValueType.Int16 or DataValueType.UInt16 or DataValueType.Int32 or DataValueType.UInt32 or
        DataValueType.Int64 or DataValueType.UInt64 or DataValueType.Float32 or DataValueType.Float64;

    private static bool IsInteger(DataValueType type) => type is
        DataValueType.Int16 or DataValueType.UInt16 or DataValueType.Int32 or DataValueType.UInt32 or
        DataValueType.Int64 or DataValueType.UInt64;

    private static T CheckedInteger<T>(Rational value, BigInteger minimum, BigInteger maximum) where T : struct, IConvertible
    {
        if (value.Denominator != BigInteger.One || value.Numerator < minimum || value.Numerator > maximum)
            throw new FormatException("工程目标不能整除为原始整数值或超出点位类型范围。");
        object converted = typeof(T) == typeof(short) ? (object)checked((short)value.Numerator)
            : typeof(T) == typeof(ushort) ? (object)checked((ushort)value.Numerator)
            : typeof(T) == typeof(int) ? (object)checked((int)value.Numerator)
            : typeof(T) == typeof(uint) ? (object)checked((uint)value.Numerator)
            : typeof(T) == typeof(long) ? (object)checked((long)value.Numerator)
            : typeof(T) == typeof(ulong) ? (object)checked((ulong)value.Numerator)
            : throw new InvalidOperationException("不支持的控制整数目标类型。");
        return (T)converted;
    }

    private readonly struct Rational : IComparable<Rational>, IEquatable<Rational>
    {
        public BigInteger Numerator { get; }
        public BigInteger Denominator { get; }

        private Rational(BigInteger numerator, BigInteger denominator)
        {
            if (denominator.IsZero)
                throw new DivideByZeroException();
            if (denominator.Sign < 0)
            {
                numerator = -numerator;
                denominator = -denominator;
            }
            var divisor = BigInteger.GreatestCommonDivisor(BigInteger.Abs(numerator), denominator);
            Numerator = numerator / divisor;
            Denominator = denominator / divisor;
        }

        public static Rational Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > MaximumTextLength)
                throw new FormatException("控制数值为空或超过允许长度。");

            var value = text.Trim();
            var index = 0;
            var negative = false;
            if (value[index] is '+' or '-')
            {
                negative = value[index] == '-';
                index++;
            }

            var digits = new System.Text.StringBuilder(value.Length);
            var integralDigits = 0;
            var fractionalDigits = 0;
            var sawDigit = false;
            while (index < value.Length && char.IsAsciiDigit(value[index]))
            {
                digits.Append(value[index++]);
                integralDigits++;
                sawDigit = true;
            }
            if (index < value.Length && value[index] == '.')
            {
                index++;
                while (index < value.Length && char.IsAsciiDigit(value[index]))
                {
                    digits.Append(value[index++]);
                    fractionalDigits++;
                    sawDigit = true;
                }
            }
            if (!sawDigit)
                throw new FormatException("控制数值格式无效。");

            var exponent = 0;
            if (index < value.Length && value[index] is 'e' or 'E')
            {
                index++;
                var exponentStart = index;
                var exponentSign = 1;
                if (index < value.Length && value[index] is '+' or '-')
                {
                    exponentSign = value[index] == '-' ? -1 : 1;
                    index++;
                }
                var exponentDigits = 0;
                while (index < value.Length && char.IsAsciiDigit(value[index]))
                {
                    if (exponent > 1000)
                        throw new FormatException("控制数值指数超出支持范围。");
                    exponent = exponent * 10 + value[index++] - '0';
                    exponentDigits++;
                }
                if (index == exponentStart || exponentDigits == 0 || exponent > 28)
                    throw new FormatException("控制数值指数必须在 -28 到 28 之间。");
                exponent *= exponentSign;
            }
            if (index != value.Length)
                throw new FormatException("控制数值格式无效。");

            var significantDigits = digits.ToString().TrimStart('0');
            if (significantDigits.Length > MaximumSignificantDigits)
                throw new FormatException("控制数值有效位数超过支持范围。");
            var numerator = significantDigits.Length == 0 ? BigInteger.Zero : BigInteger.Parse(significantDigits, CultureInfo.InvariantCulture);
            if (negative)
                numerator = -numerator;
            var scale = fractionalDigits - exponent;
            while (scale > 0 && numerator % 10 == 0)
            {
                numerator /= 10;
                scale--;
            }
            if (scale > 28 || scale < -28)
                throw new FormatException("控制数值超出有限十进制指数支持范围。");
            return scale >= 0
                ? new Rational(numerator, BigInteger.Pow(10, scale))
                : new Rational(numerator * BigInteger.Pow(10, -scale), BigInteger.One);
        }

        public static Rational FromDecimal(decimal value) => Parse(value.ToString(CultureInfo.InvariantCulture));

        public static Rational FromDouble(double value)
        {
            if (!double.IsFinite(value))
                throw new FormatException("倍率和偏移必须是有限数值。");
            return Parse(value.ToString("R", CultureInfo.InvariantCulture));
        }

        public static Rational FromRawValue(object value) => value switch
        {
            sbyte or byte or short or ushort or int or uint or long or ulong or decimal => Parse(Convert.ToString(value, CultureInfo.InvariantCulture)!),
            float number when float.IsFinite(number) => Parse(number.ToString("R", CultureInfo.InvariantCulture)),
            double number when double.IsFinite(number) => Parse(number.ToString("R", CultureInfo.InvariantCulture)),
            _ => throw new FormatException("回读值不是受支持的有限数值类型。")
        };

        public decimal ToExactDecimal()
        {
            if (!TryToDecimal(out var value))
                throw new FormatException("工程值超出精确十进制支持范围。");
            return value;
        }

        public bool TryToDecimal(out decimal value)
        {
            var denominator = Denominator;
            var twos = 0;
            var fives = 0;
            while (denominator % 2 == 0) { denominator /= 2; twos++; }
            while (denominator % 5 == 0) { denominator /= 5; fives++; }
            var scale = Math.Max(twos, fives);
            if (denominator != BigInteger.One || scale > 28)
            {
                value = default;
                return false;
            }

            var coefficient = BigInteger.Abs(Numerator) * BigInteger.Pow(2, scale - twos) * BigInteger.Pow(5, scale - fives);
            if (coefficient > DecimalMaximum)
            {
                value = default;
                return false;
            }
            var low = (int)(uint)(coefficient & uint.MaxValue);
            var middle = (int)(uint)((coefficient >> 32) & uint.MaxValue);
            var high = (int)(uint)((coefficient >> 64) & uint.MaxValue);
            value = new decimal(low, middle, high, Numerator.Sign < 0, (byte)scale);
            return true;
        }

        public float ToSingle() => (float)ToIeee(bits: 32);
        public double ToDouble() => ToIeee(bits: 64);

        private double ToIeee(int bits)
        {
            if (Numerator.IsZero)
                return 0d;
            var precision = bits == 32 ? 24 : 53;
            var bias = bits == 32 ? 127 : 1023;
            var minimumNormalExponent = 1 - bias;
            var maximumExponent = bias;
            var signShift = bits - 1;
            var numerator = BigInteger.Abs(Numerator);
            var denominator = Denominator;
            var exponent = BitLength(numerator) - BitLength(denominator);
            if (CompareWithPowerOfTwo(numerator, denominator, exponent) < 0)
                exponent--;

            BigInteger significand;
            int exponentField;
            if (exponent >= minimumNormalExponent)
            {
                significand = RoundScaled(numerator, denominator, precision - 1 - exponent);
                if (significand == BigInteger.One << precision)
                {
                    significand >>= 1;
                    exponent++;
                }
                if (exponent > maximumExponent)
                    throw new FormatException("浮点控制值超出协议类型范围。");
                exponentField = exponent + bias;
                significand -= BigInteger.One << (precision - 1);
            }
            else
            {
                significand = RoundScaled(numerator, denominator, precision - 1 - minimumNormalExponent);
                if (significand.IsZero)
                    throw new FormatException("非零控制值量化后下溢为零。");
                if (significand >= BigInteger.One << (precision - 1))
                {
                    exponentField = 1;
                    significand = BigInteger.Zero;
                }
                else
                    exponentField = 0;
            }

            var fractionBits = precision - 1;
            var sign = Numerator.Sign < 0 ? BigInteger.One << signShift : BigInteger.Zero;
            var bitPattern = sign | ((BigInteger)exponentField << fractionBits) | significand;
            if (bits == 32)
                return BitConverter.Int32BitsToSingle((int)(uint)bitPattern);
            return BitConverter.Int64BitsToDouble((long)(ulong)bitPattern);
        }

        private static BigInteger RoundScaled(BigInteger numerator, BigInteger denominator, int binaryShift)
        {
            if (binaryShift >= 0)
                numerator <<= binaryShift;
            else
                denominator <<= -binaryShift;
            var quotient = BigInteger.DivRem(numerator, denominator, out var remainder);
            var comparison = (remainder << 1).CompareTo(denominator);
            if (comparison > 0 || comparison == 0 && !quotient.IsEven)
                quotient++;
            return quotient;
        }

        private static int CompareWithPowerOfTwo(BigInteger numerator, BigInteger denominator, int exponent) =>
            exponent >= 0 ? numerator.CompareTo(denominator << exponent) : (numerator << -exponent).CompareTo(denominator);

        private static int BitLength(BigInteger value) => (int)value.GetBitLength();

        public int CompareTo(Rational other) => (Numerator * other.Denominator).CompareTo(other.Numerator * Denominator);
        public bool Equals(Rational other) => Numerator == other.Numerator && Denominator == other.Denominator;
        public override bool Equals(object? obj) => obj is Rational other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Numerator, Denominator);
        public Rational Abs() => new(BigInteger.Abs(Numerator), Denominator);
        public static Rational operator +(Rational left, Rational right) => new(left.Numerator * right.Denominator + right.Numerator * left.Denominator, left.Denominator * right.Denominator);
        public static Rational operator -(Rational left, Rational right) => new(left.Numerator * right.Denominator - right.Numerator * left.Denominator, left.Denominator * right.Denominator);
        public static Rational operator *(Rational left, Rational right) => new(left.Numerator * right.Numerator, left.Denominator * right.Denominator);
        public static Rational operator /(Rational left, Rational right) => new(left.Numerator * right.Denominator, left.Denominator * right.Numerator);
        public static bool operator <(Rational left, Rational right) => left.CompareTo(right) < 0;
        public static bool operator >(Rational left, Rational right) => left.CompareTo(right) > 0;
        public static bool operator <=(Rational left, Rational right) => left.CompareTo(right) <= 0;
        public static bool operator >=(Rational left, Rational right) => left.CompareTo(right) >= 0;
        public static bool operator ==(Rational left, Rational right) => left.Equals(right);
        public static bool operator !=(Rational left, Rational right) => !left.Equals(right);
    }
}
