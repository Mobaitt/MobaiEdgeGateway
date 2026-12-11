// 业务说明：本通信适配模块负责Modbus 点位地址、寄存器读写与设备连接的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using EdgeGateway.Domain.Connections;
using EdgeGateway.Domain.Modbus;
using NModbus;

namespace EdgeGateway.Infrastructure.Communication.Modbus;

/// <summary>持有一个 Modbus 物理连接及其协议主站，供同一连接上的设备采集和控制请求共享。</summary>
internal sealed class ModbusSession : IDisposable
{
    private ModbusConnectionResources? _resources;
    private string? _configurationKey;

    public bool IsConnected => _resources is not null;
    public IModbusMaster? Master => _resources?.Master;

    public bool Matches(Connection connection) =>
        IsConnected && string.Equals(_configurationKey, BuildConfigurationKey(connection), StringComparison.OrdinalIgnoreCase);

    public async Task ConnectAsync(Connection connection, int timeoutMs, CancellationToken cancellationToken)
    {
        Disconnect();
        try
        {
            _resources = await ConnectionSessionFactory.CreateAsync(connection, timeoutMs, cancellationToken);
            _configurationKey = BuildConfigurationKey(connection);
        }
        catch
        {
            Disconnect();
            throw;
        }
    }

    public void Interrupt() => _resources?.Interrupt();

    public void Disconnect()
    {
        var resources = _resources;
        _resources = null;
        _configurationKey = null;
        resources?.Dispose();
    }

    public void Dispose() => Disconnect();

    private static string BuildConfigurationKey(Connection connection) => connection.ModbusMode switch
    {
        ModbusConnectionMode.Tcp => $"TCP|{connection.Address.Trim()}|{connection.Port ?? 502}",
        ModbusConnectionMode.Rtu => $"RTU|{ConnectionAddressNormalizer.NormalizeSerialAddress(connection.Address)}|{connection.ModbusBaudRate}|{connection.ModbusDataBits}|{(int)connection.ModbusParity}|{(int)connection.ModbusStopBits}",
        _ => throw new InvalidOperationException($"Unsupported Modbus connection mode: {connection.ModbusMode}")
    };
}
