namespace EdgeGateway.Domain.Modbus;

/// <summary>Modbus 传输层：TCP/IP 或 RTU 串口。</summary>
public enum ModbusConnectionMode
{
    Tcp = 0,
    Rtu = 1
}

/// <summary>RTU 串口校验位。</summary>
public enum ModbusParity
{
    None = 0,
    Even = 1,
    Odd = 2
}

/// <summary>RTU 串口停止位。</summary>
public enum ModbusStopBits
{
    One = 1,
    Two = 2
}
