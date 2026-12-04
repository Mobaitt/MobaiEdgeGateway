using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Modbus;
using EdgeGateway.Infrastructure.Communication.Modbus;
using System.Reflection;
using Xunit;

namespace EdgeGateway.Tests;

public class ModbusFormatCompatibilityTests
{
    private static object? Decode(DataPoint point, params ushort[] registers) =>
        typeof(ModbusCollectionStrategy).GetMethod("ParseRegisterValue", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [point, registers, 0]);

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
        var encoded = (ushort[])typeof(ModbusCollectionStrategy).GetMethod("ConvertToRegisters", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [point, expected])!;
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
        var encoded = (ushort[])typeof(ModbusCollectionStrategy).GetMethod("ConvertToRegisters", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [point, 1.5d])!;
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
    public void InvalidFormatsAreRejectedAndNonFiniteReadingsAreBad()
    {
        Assert.NotNull(ModbusPointConfiguration.Normalize(new DataPoint { Address = "40001", DataType = DataValueType.Bool }));
        Assert.NotNull(ModbusPointConfiguration.Normalize(new DataPoint { Address = "40001", DataType = DataValueType.Int16, ModbusByteOrder = ModbusByteOrder.CDAB }));
        Assert.NotNull(ModbusPointConfiguration.Normalize(new DataPoint { Address = "40001.0", Scale = 2 }));
        Assert.NotNull(ModbusPointConfiguration.Normalize(new DataPoint { Address = "40001", DataType = DataValueType.Int64 }));
        var point = new DataPoint { Address = "40001", DataType = DataValueType.Float32, RegisterLength = 2 };
        var raw = Decode(point, 0x7FC0, 0);
        var collected = (CollectedData)typeof(ModbusCollectionStrategy).GetMethod("CreateCollectedData", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [point, "device", raw, null, null])!;
        Assert.Null(collected.Value);
        Assert.Equal(DataQuality.Bad, collected.Quality);
    }
}
