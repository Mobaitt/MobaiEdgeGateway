// 业务说明：本通信适配模块负责Modbus 点位地址、寄存器读写与设备连接的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Modbus;

namespace EdgeGateway.Infrastructure.Communication.Modbus;

/// <summary>按点位数据类型、字节序、倍率和偏移，在 Modbus 寄存器原始值与工程值之间转换。</summary>
public static class ModbusValueConverter
{
    public static object? ParseRegisterValue(DataPoint point, ushort[] registers, int index)
    {
        if (index >= registers.Length)
            return null;

        if (point.RegisterLength == 1 && point.ModbusByteOrder == ModbusByteOrder.BADC)
        {
            registers = (ushort[])registers.Clone();
            registers[index] = SwapRegisterBytes(registers[index]);
        }
        if (ModbusAddress.Parse(point.Address).BitIndex is { } bitIndex)
            return (registers[index] & (1 << bitIndex)) != 0;

        if (point.DataType == DataValueType.Hex)
            return registers[index].ToString("X4");
        if (point.DataType == DataValueType.Binary)
            return Convert.ToString(registers[index], 2).PadLeft(16, '0');

        return point.RegisterLength switch
        {
            1 => Parse16BitValue(point.DataType, registers, index),
            2 => Parse32BitValue(point.DataType, registers, index, point.ModbusByteOrder ?? ModbusByteOrder.ABCD),
            4 => Parse64BitValue(point.DataType, registers, index, point.ModbusByteOrder ?? ModbusByteOrder.ABCD),
            _ => Parse16BitValue(point.DataType, registers, index)
        };
    }

    public static CollectedData CreateCollectedData(
        DataPoint point,
        string deviceCode,
        object? value,
        ushort[]? registers = null,
        string? error = null)
    {
        var rawValue = value;
        value = ModbusPointConfiguration.ApplyTransform(point, value);
        return new CollectedData
        {
            Tag = point.Tag,
            DataPointName = point.Name,
            DataPointId = point.Id,
            DeviceId = point.DeviceId,
            DeviceName = deviceCode,
            Value = value,
            RawValue = rawValue is double d && !double.IsFinite(d) || rawValue is float f && !float.IsFinite(f) ? null : rawValue,
            RawRegisters = registers,
            ErrorMessage = error ?? (value == null ? "设备读数为空或为非有限数值，请检查地址、类型和字节序" : null),
            Unit = point.Unit,
            Quality = value != null ? DataQuality.Good : DataQuality.Bad,
            Timestamp = DateTime.UtcNow
        };
    }

    public static ushort[] ConvertToRegisters(DataPoint point, object value)
    {
        return point.DataType switch
        {
            DataValueType.Bool => [Convert.ToBoolean(value) ? (ushort)1 : (ushort)0],
            DataValueType.Int16 => [(ushort)Convert.ToInt16(value)],
            DataValueType.UInt16 => [Convert.ToUInt16(value)],
            DataValueType.Hex => [Convert.ToUInt16(value)],
            DataValueType.Binary => [Convert.ToUInt16(value)],
            DataValueType.Int32 => FromBytes(BitConverter.GetBytes(Convert.ToInt32(value)), point.ModbusByteOrder ?? ModbusByteOrder.ABCD),
            DataValueType.UInt32 => FromBytes(BitConverter.GetBytes(Convert.ToUInt32(value)), point.ModbusByteOrder ?? ModbusByteOrder.ABCD),
            DataValueType.Float32 => FromBytes(BitConverter.GetBytes(Convert.ToSingle(value)), point.ModbusByteOrder ?? ModbusByteOrder.ABCD),
            DataValueType.Int64 => FromBytes(BitConverter.GetBytes(Convert.ToInt64(value)), point.ModbusByteOrder ?? ModbusByteOrder.ABCD),
            DataValueType.UInt64 => FromBytes(BitConverter.GetBytes(Convert.ToUInt64(value)), point.ModbusByteOrder ?? ModbusByteOrder.ABCD),
            DataValueType.Float64 => FromBytes(BitConverter.GetBytes(Convert.ToDouble(value)), point.ModbusByteOrder ?? ModbusByteOrder.ABCD),
            _ => throw new InvalidOperationException($"Unsupported write type: {point.DataType}")
        };
    }

    private static object? Parse16BitValue(DataValueType dataType, ushort[] registers, int index)
    {
        if (index >= registers.Length)
            return null;

        return dataType switch
        {
            DataValueType.Bool => registers[index] != 0,
            DataValueType.Int16 => (short)registers[index],
            DataValueType.UInt16 => registers[index],
            _ => registers[index]
        };
    }

    private static object? Parse32BitValue(DataValueType dataType, ushort[] registers, int index, ModbusByteOrder byteOrder)
    {
        if (index + 1 >= registers.Length)
            return null;

        return dataType switch
        {
            DataValueType.Int32 => BitConverter.ToInt32(GetBytes(registers[index], registers[index + 1], byteOrder), 0),
            DataValueType.UInt32 => BitConverter.ToUInt32(GetBytes(registers[index], registers[index + 1], byteOrder), 0),
            DataValueType.Float32 => BitConverter.ToSingle(GetBytes(registers[index], registers[index + 1], byteOrder), 0),
            _ => BitConverter.ToInt32(GetBytes(registers[index], registers[index + 1], byteOrder), 0)
        };
    }

    private static object? Parse64BitValue(DataValueType dataType, ushort[] registers, int index, ModbusByteOrder byteOrder)
    {
        if (index + 3 >= registers.Length)
            return null;

        var bytes = Get64BitBytes(registers, index, byteOrder);
        return dataType switch
        {
            DataValueType.Int64 => BitConverter.ToInt64(bytes, 0),
            DataValueType.UInt64 => BitConverter.ToUInt64(bytes, 0),
            DataValueType.Float64 => BitConverter.ToDouble(bytes, 0),
            _ => BitConverter.ToInt64(bytes, 0)
        };
    }

    private static byte[] GetBytes(ushort highWord, ushort lowWord, ModbusByteOrder byteOrder)
    {
        var highBytes = BitConverter.GetBytes(highWord);
        var lowBytes = BitConverter.GetBytes(lowWord);
        return byteOrder switch
        {
            ModbusByteOrder.ABCD => [lowBytes[0], lowBytes[1], highBytes[0], highBytes[1]],
            ModbusByteOrder.CDAB => [highBytes[0], highBytes[1], lowBytes[0], lowBytes[1]],
            ModbusByteOrder.BADC => [lowBytes[1], lowBytes[0], highBytes[1], highBytes[0]],
            ModbusByteOrder.DCBA => [highBytes[1], highBytes[0], lowBytes[1], lowBytes[0]],
            _ => [highBytes[0], highBytes[1], lowBytes[0], lowBytes[1]]
        };
    }

    private static byte[] Get64BitBytes(ushort[] registers, int index, ModbusByteOrder byteOrder)
    {
        var wireBytes = new byte[8];
        for (var wordIndex = 0; wordIndex < 4; wordIndex++)
        {
            var register = registers[index + wordIndex];
            wireBytes[wordIndex * 2] = (byte)(register >> 8);
            wireBytes[wordIndex * 2 + 1] = (byte)register;
        }

        // 64 位排列按四个 16 位字处理：ABCD、CDAB、BADC、DCBA。
        var logicalBytes = Reorder64BitWords(wireBytes, byteOrder);
        Array.Reverse(logicalBytes);
        return logicalBytes;
    }

    private static ushort[] FromBytes(byte[] bytes, ModbusByteOrder byteOrder)
    {
        if (bytes.Length is not (4 or 8))
            throw new InvalidOperationException("Only 32-bit and 64-bit values can be converted to Modbus registers.");

        if (bytes.Length == 8)
        {
            var logicalBytes = (byte[])bytes.Clone();
            Array.Reverse(logicalBytes);
            return ToRegisters(Reorder64BitWords(logicalBytes, byteOrder));
        }

        return byteOrder switch
        {
            ModbusByteOrder.ABCD => [ToRegister(bytes[3], bytes[2]), ToRegister(bytes[1], bytes[0])],
            ModbusByteOrder.CDAB => [ToRegister(bytes[1], bytes[0]), ToRegister(bytes[3], bytes[2])],
            ModbusByteOrder.BADC => [ToRegister(bytes[2], bytes[3]), ToRegister(bytes[0], bytes[1])],
            ModbusByteOrder.DCBA => [ToRegister(bytes[0], bytes[1]), ToRegister(bytes[2], bytes[3])],
            _ => [ToRegister(bytes[3], bytes[2]), ToRegister(bytes[1], bytes[0])]
        };
    }

    private static byte[] Reorder64BitWords(byte[] bytes, ModbusByteOrder byteOrder) => byteOrder switch
    {
        ModbusByteOrder.ABCD => [.. bytes],
        ModbusByteOrder.CDAB => [.. bytes[6..8], .. bytes[4..6], .. bytes[2..4], .. bytes[0..2]],
        ModbusByteOrder.BADC => [bytes[1], bytes[0], bytes[3], bytes[2], bytes[5], bytes[4], bytes[7], bytes[6]],
        ModbusByteOrder.DCBA => [bytes[7], bytes[6], bytes[5], bytes[4], bytes[3], bytes[2], bytes[1], bytes[0]],
        _ => [.. bytes]
    };

    private static ushort[] ToRegisters(byte[] bytes)
    {
        var registers = new ushort[bytes.Length / 2];
        for (var index = 0; index < registers.Length; index++)
            registers[index] = ToRegister(bytes[index * 2], bytes[index * 2 + 1]);
        return registers;
    }

    public static ushort SwapRegisterBytes(ushort value) => (ushort)((value >> 8) | (value << 8));
    private static ushort ToRegister(byte high, byte low) => (ushort)((high << 8) | low);
}
