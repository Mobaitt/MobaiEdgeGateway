// 业务说明：比较设备更新前后的物理连接配置，并在控制期间识别连接参数是否发生变化。
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EdgeGateway.Domain.Devices;

namespace EdgeGateway.Application.DataPoints;

/// <summary>生成不含连接凭据明文的连接配置摘要，用于运行期变更检测。</summary>
public static class ControlConnectionFingerprint
{
    /// <summary>对设备与共享连接参数计算稳定摘要，不将凭证写入摘要字段以外的位置。</summary>
    public static string Compute(Device device)
    {
        var connection = device.Connection;
        var connectionConfigurationHash = Hash(connection?.ConfigurationJson ?? string.Empty);
        return Hash(JsonSerializer.Serialize(new
        {
            connectionId = device.ConnectionId,
            connectionVersion = connection?.ConfigurationVersion ?? 0,
            driverId = device.DriverId,
            protocol = device.Protocol.ToString(),
            deviceAddress = device.Address,
            devicePort = device.Port,
            connectionAddress = connection?.Address,
            connectionPort = connection?.Port,
            connectionTimeoutMs = connection?.TimeoutMs,
            connectionDriverId = connection?.DriverId,
            connectionProtocol = connection?.Protocol.ToString(),
            connectionConfigurationVersion = connection?.ConfigurationVersion,
            connectionConfigurationHash,
            connectionModbusMode = connection?.ModbusMode.ToString(),
            connectionModbusBaudRate = connection?.ModbusBaudRate,
            connectionModbusDataBits = connection?.ModbusDataBits,
            connectionModbusParity = connection?.ModbusParity.ToString(),
            connectionModbusStopBits = connection?.ModbusStopBits.ToString(),
            modbusMode = device.ModbusMode.ToString(),
            baudRate = device.ModbusBaudRate,
            dataBits = device.ModbusDataBits,
            parity = device.ModbusParity.ToString(),
            stopBits = device.ModbusStopBits.ToString()
        }));
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
