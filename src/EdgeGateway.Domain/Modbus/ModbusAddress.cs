using System.Globalization;

namespace EdgeGateway.Domain.Modbus;

/// <summary>完整 Modbus 引用地址。区域前缀 0/1/3/4，序号从 1 开始；线上的偏移从 0 开始。</summary>
public readonly record struct ModbusAddress(byte FunctionCode, ushort Offset, byte? BitIndex = null)
{
    public bool IsReadOnly => FunctionCode is 2 or 4;

    public static ModbusAddress Parse(string address)
    {
        var parts = address.Trim().Split('.');
        if (parts.Length > 2) throw new FormatException("Invalid Modbus bit address");
        var text = parts[0];
        byte? bitIndex = null;
        if (parts.Length == 2)
        {
            if (!byte.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var bit) || bit > 15)
                throw new FormatException("Modbus 位索引须为 0～15");
            bitIndex = bit;
        }
        if (text.Length is not (5 or 6) || text.Any(c => c is < '0' or > '9'))
            throw new FormatException("Modbus 地址须包含数据区前缀，例如 00001、10001、30001、40001");
        var function = text[0] switch { '0' => 1, '1' => 2, '3' => 4, '4' => 3, _ => 0 };
        if (function == 0 || !int.TryParse(text[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number is < 1 or > 65536)
            throw new FormatException("Modbus 地址序号须为 1～65536");
        if (bitIndex.HasValue && function is not (3 or 4)) throw new FormatException("位索引仅用于保持寄存器或输入寄存器");
        return new ModbusAddress((byte)function, (ushort)(number - 1), bitIndex);
    }

    public override string ToString()
    {
        var prefix = FunctionCode switch { 1 => '0', 2 => '1', 3 => '4', 4 => '3', _ => throw new FormatException("Invalid Modbus function code") };
        return prefix + ((int)Offset + 1).ToString(Offset < 9999 ? "D4" : "D5", CultureInfo.InvariantCulture)
            + (BitIndex.HasValue ? "." + BitIndex.Value.ToString(CultureInfo.InvariantCulture) : "");
    }

    /// <summary>保留旧版 ParseAddress 的实际线偏移，不能直接将旧字符串视为新版引用地址。</summary>
    public static ModbusAddress FromLegacy(string address, int? functionCode)
    {
        if (!ushort.TryParse(address, NumberStyles.None, CultureInfo.InvariantCulture, out var raw))
            throw new FormatException($"Invalid legacy Modbus address: {address}");
        var offset = raw >= 40000 ? raw - 40000 : raw >= 30000 ? raw - 30000 : raw >= 10000 ? raw - 10000 : raw;
        var function = functionCode ?? 3;
        if (function is < 1 or > 4) throw new FormatException("Invalid legacy Modbus function code");
        return new ModbusAddress((byte)function, (ushort)offset);
    }
}
