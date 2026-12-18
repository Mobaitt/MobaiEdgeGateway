// 业务说明：验证设备控制数值转换对整数精度、工程比例、浮点量化和读回容差的业务边界。
using EdgeGateway.Application.DataPoints;
using EdgeGateway.Domain.DataPoints;
using Xunit;

namespace EdgeGateway.Tests.Unit;

public sealed class ControlNumericConverterTests
{
    [Fact]
    public void IntegerInputRejectsDecimalPrecisionThatWouldRoundToOne()
    {
        Assert.Throws<FormatException>(() => ControlNumericConverter.ParseInteger("1.00000000000000000000000000001"));
        Assert.Equal(System.Numerics.BigInteger.Parse("9007199254740993"),
            ControlNumericConverter.ParseInteger("9007199254740993"));
    }

    [Fact]
    public void EngineeringIntegerConversionUsesNegativeScaleOffsetAndExactDivisibility()
    {
        var point = new DataPoint { DataType = DataValueType.Int32, Scale = -2, Offset = 10 };

        Assert.Equal(4, Assert.IsType<int>(ControlNumericConverter.NormalizeEngineeringValue(point, "2")));
        Assert.Throws<FormatException>(() => ControlNumericConverter.NormalizeEngineeringValue(point, "3"));
    }

    /// <summary>协议原始值归一化必须保留 Int、UInt 与 IEEE 浮点类型，防止类型提升改变写入语义。</summary>
    [Fact]
    public void RawControlNormalizationPreservesProtocolNumericTypes()
    {
        Assert.IsType<short>(ControlValueNormalizer.Normalize(new DataPoint { DataType = DataValueType.Int16 }, "7"));
        Assert.IsType<ushort>(ControlValueNormalizer.Normalize(new DataPoint { DataType = DataValueType.UInt16 }, "7"));
        Assert.IsType<int>(ControlValueNormalizer.Normalize(new DataPoint { DataType = DataValueType.Int32 }, "7"));
        Assert.IsType<uint>(ControlValueNormalizer.Normalize(new DataPoint { DataType = DataValueType.UInt32 }, "7"));
        Assert.IsType<long>(ControlValueNormalizer.Normalize(new DataPoint { DataType = DataValueType.Int64 }, "7"));
        Assert.IsType<ulong>(ControlValueNormalizer.Normalize(new DataPoint { DataType = DataValueType.UInt64 }, "7"));
        Assert.IsType<float>(ControlValueNormalizer.Normalize(new DataPoint { DataType = DataValueType.Float32 }, "7"));
        Assert.IsType<double>(ControlValueNormalizer.Normalize(new DataPoint { DataType = DataValueType.Float64 }, "7"));
    }

    [Fact]
    public void Float32IsQuantizedOnceAndNonzeroUnderflowIsRejected()
    {
        Assert.Equal(16_777_216f, ControlNumericConverter.QuantizeFloat32("16777217"));

        var point = new DataPoint { DataType = DataValueType.Float32, Scale = 1e28, Offset = 0 };
        Assert.Throws<FormatException>(() => ControlNumericConverter.NormalizeEngineeringValue(point, "1e-28"));
    }

    [Fact]
    public void ZeroToleranceComparesIntegerRawValuesAndPositiveToleranceCannotExpandRange()
    {
        var point = new DataPoint
        {
            DataType = DataValueType.Int64,
            Scale = 0.1,
            Offset = 0,
            ControlMin = "0",
            ControlMax = "10",
            ControlTolerance = "0"
        };
        Assert.False(ControlPolicyValidator.IsWithinTolerance(point, 9_007_199_254_740_992L, 9_007_199_254_740_993L));

        point.ControlTolerance = "0.2";
        Assert.True(ControlPolicyValidator.IsWithinTolerance(point, 50L, 52L));
        Assert.False(ControlPolicyValidator.IsWithinTolerance(point, 50L, 103L));
    }

    [Fact]
    public void FloatZeroToleranceUsesQuantizedProtocolValueIncludingSignedZero()
    {
        var point = new DataPoint { DataType = DataValueType.Float64, Scale = 1, Offset = 0, ControlTolerance = "0" };

        Assert.True(ControlNumericConverter.IsWithinTolerance(point, -0d, 0d, 0m, null, null));
        Assert.False(ControlNumericConverter.IsWithinTolerance(point, 1d, Math.BitIncrement(1d), 0m, null, null));
    }
}
