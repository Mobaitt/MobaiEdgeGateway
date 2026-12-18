// 业务说明：本测试模块围绕Modbus 点位地址、寄存器读写与设备连接验证正常流程、异常处理和生命周期边界，确保问题能以自动化场景稳定复现。
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Modbus;
using EdgeGateway.Infrastructure.Communication.Modbus;
using Xunit;

namespace EdgeGateway.Tests;
/// <summary>
/// 验证Modbus 点位地址、寄存器读写与设备连接的关键业务行为，重点覆盖输入边界、失败恢复和并发时的结果一致性。
/// </summary>

public class ModbusFormatCompatibilityTests
{
    private static object? Decode(DataPoint point, params ushort[] registers) =>
        ModbusValueConverter.ParseRegisterValue(point, registers, 0);

    [Theory]
    [InlineData(ModbusByteOrder.ABCD, 0x42F6, 0xE979)]
    [InlineData(ModbusByteOrder.BADC, 0xF642, 0x79E9)]
    [InlineData(ModbusByteOrder.CDAB, 0xE979, 0x42F6)]
    [InlineData(ModbusByteOrder.DCBA, 0x79E9, 0xF642)]
    public void Float32MatchesReferenceVectorsAndWriteIsInverse(ModbusByteOrder order, ushort first, ushort second)
    {
        var point = new DataPoint { Address = "40001", DataType = DataValueType.Float32, RegisterLength = 2, ModbusByteOrder = order };
        var expected = BitConverter.Int32BitsToSingle(0x42F6E979);
        Assert.Equal(expected, Decode(point, first, second));
        var encoded = ModbusValueConverter.ConvertToRegisters(point, expected);
        Assert.Equal(new[] { first, second }, encoded);
    }

    [Theory]
    [InlineData(ModbusByteOrder.ABCD, 0x3FF8, 0, 0, 0)]
    [InlineData(ModbusByteOrder.BADC, 0xF83F, 0, 0, 0)]
    [InlineData(ModbusByteOrder.CDAB, 0, 0, 0, 0x3FF8)]
    [InlineData(ModbusByteOrder.DCBA, 0, 0, 0, 0xF83F)]
    public void Float64MatchesReferenceWordOrder(ModbusByteOrder order, ushort a, ushort b, ushort c, ushort d)
    {
        var point = new DataPoint { Address = "40001", DataType = DataValueType.Float64, RegisterLength = 4, ModbusByteOrder = order };
        Assert.Equal(1.5d, Decode(point, a, b, c, d));
        var encoded = ModbusValueConverter.ConvertToRegisters(point, 1.5d);
        Assert.Equal(new[] { a, b, c, d }, encoded);
    }

    [Fact]
    public void ByteSwapOccursBeforeSignedAndBooleanDecoding()
    {
        Assert.Equal((short)-2, Decode(new DataPoint { Address = "40001", DataType = DataValueType.Int16, ModbusByteOrder = ModbusByteOrder.BADC }, 0xFEFF));
        Assert.Equal(true, Decode(new DataPoint { Address = "40001.15", DataType = DataValueType.Bool, ModbusByteOrder = ModbusByteOrder.BADC }, 0x0080));
        Assert.Equal(false, Decode(new DataPoint { Address = "40001.15", DataType = DataValueType.Bool, ModbusByteOrder = ModbusByteOrder.ABCD }, 0x0080));
    }

    [Fact]
    public void WholeRegistersCanBeConfiguredAndDecodedAsBoolean()
    {
        var holding = new DataPoint { Address = "40004", DataType = DataValueType.Bool };
        Assert.Null(ModbusPointConfiguration.Normalize(holding));
        Assert.Equal("40004", holding.Address);
        Assert.Equal((byte)1, holding.RegisterLength);
        Assert.Equal(false, Decode(holding, 0));
        Assert.Equal(true, Decode(holding, 1));
        Assert.Equal(true, Decode(holding, 0x8000));

        holding.IsControllable = true;
        Assert.NotNull(ModbusPointConfiguration.Normalize(holding));

        var input = new DataPoint { Address = "30004", DataType = DataValueType.Bool };
        Assert.Null(ModbusPointConfiguration.Normalize(input));
        input.IsControllable = true;
        Assert.NotNull(ModbusPointConfiguration.Normalize(input));
    }

    [Fact]
    public void InvalidNormalizationDoesNotPartiallyMutateTrackedPoint()
    {
        var point = new DataPoint
        {
            Address = "40004.2",
            DataType = DataValueType.Float32,
            RegisterLength = 3,
            ModbusByteOrder = ModbusByteOrder.CDAB,
            Scale = 2
        };

        Assert.NotNull(ModbusPointConfiguration.Normalize(point));

        Assert.Equal("40004.2", point.Address);
        Assert.Equal(DataValueType.Float32, point.DataType);
        Assert.Equal((byte)3, point.RegisterLength);
        Assert.Equal(ModbusByteOrder.CDAB, point.ModbusByteOrder);
    }

    [Fact]
    public void InvalidFormatsAreRejectedAndNonFiniteReadingsAreBad()
    {
        Assert.NotNull(ModbusPointConfiguration.Normalize(new DataPoint { Address = "40001", DataType = DataValueType.Int16, ModbusByteOrder = ModbusByteOrder.CDAB }));
        Assert.NotNull(ModbusPointConfiguration.Normalize(new DataPoint { Address = "40001.0", Scale = 2 }));
        Assert.NotNull(ModbusPointConfiguration.Normalize(new DataPoint { Address = "40001", DataType = DataValueType.Int64 }));
        var point = new DataPoint { Address = "40001", DataType = DataValueType.Float32, RegisterLength = 2 };
        var raw = Decode(point, 0x7FC0, 0);
        var collected = ModbusValueConverter.CreateCollectedData(point, "device", raw);
        Assert.Null(collected.Value);
        Assert.Equal(DataQuality.Bad, collected.Quality);
    }
}
