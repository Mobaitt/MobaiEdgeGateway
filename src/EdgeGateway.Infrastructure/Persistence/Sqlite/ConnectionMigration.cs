// 业务说明：本持久化模块将设备通信连接的配置、共享与生命周期映射到 SQLite 数据，负责查询、事务、迁移或恢复，不改变领域业务语义。
using EdgeGateway.Domain.Connections;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Modbus;
using Microsoft.EntityFrameworkCore;

namespace EdgeGateway.Infrastructure.Persistence.Sqlite;

/// <summary>把旧版设备连接配置和共享生命周期数据迁移到当前结构，同时保留已有业务数据和兼容语义。 原有设计说明：Backfills shared physical connection records without changing device or point identity.</summary>
internal static partial class ConnectionMigration
{
    public static async Task ApplyAsync(GatewayDbContext db)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        var devices = await db.Devices
            .Where(device => device.Protocol == CollectionProtocol.Modbus && device.ConnectionId == null)
            .OrderBy(device => device.Id)
            .ToListAsync();

        var rtuDevices = devices.Where(device => device.ModbusMode == ModbusConnectionMode.Rtu).ToList();
        var unsupportedModes = devices
            .Where(device => device.ModbusMode is not ModbusConnectionMode.Rtu and not ModbusConnectionMode.Tcp)
            .ToList();
        if (unsupportedModes.Count > 0)
            throw new InvalidOperationException(
                "Connection migration found Modbus devices with an unsupported connection mode: " +
                string.Join(", ", unsupportedModes.Select(device => $"{device.Name} (ID={device.Id}, mode={(int)device.ModbusMode})")));

        ValidateRtuConfigurations(rtuDevices);

        foreach (var group in rtuDevices.GroupBy(device => ConnectionAddressNormalizer.NormalizeSerialAddress(device.Address), StringComparer.Ordinal))
        {
            var first = group.First();
            var connection = CreateConnection(first, $"Modbus RTU - {ConnectionAddressNormalizer.NormalizeSerialAddress(first.Address)}");
            db.Connections.Add(connection);
            foreach (var device in group)
                device.Connection = connection;
        }

        foreach (var device in devices.Where(device => device.ModbusMode == ModbusConnectionMode.Tcp))
        {
            var connection = CreateConnection(device, $"Modbus TCP - {device.Name}");
            db.Connections.Add(connection);
            device.Connection = connection;
        }

        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    private static void ValidateRtuConfigurations(IReadOnlyCollection<Device> devices)
    {
        var conflicts = devices
            .GroupBy(device => ConnectionAddressNormalizer.NormalizeSerialAddress(device.Address), StringComparer.Ordinal)
            .Select(group => new
            {
                Port = group.Key,
                Configurations = group.GroupBy(device => new SerialConfiguration(
                    device.ModbusBaudRate,
                    device.ModbusDataBits,
                    device.ModbusParity,
                    device.ModbusStopBits)).ToList(),
                Devices = group.ToList()
            })
            .Where(group => group.Configurations.Count > 1)
            .ToList();

        if (conflicts.Count == 0)
            return;

        var details = conflicts.SelectMany(conflict => conflict.Configurations.Select(configuration =>
            $"{conflict.Port}: {string.Join(", ", configuration.Select(device => $"{device.Name} (ID={device.Id})"))} => " +
            $"{configuration.Key.BaudRate}/{configuration.Key.DataBits}/{configuration.Key.Parity}/{configuration.Key.StopBits}"));

        throw new InvalidOperationException(
            "Connection migration stopped because RTU devices use conflicting settings on the same serial port. " +
            "Resolve the listed devices, back up the database, then restart. " + string.Join(" | ", details));
    }

    private static Connection CreateConnection(Device device, string name) => new()
    {
        Name = name,
        Protocol = device.Protocol,
        DriverId = device.DriverId,
        IsEnabled = true,
        TimeoutMs = 5000,
        ConfigurationVersion = 1,
        ModbusMode = device.ModbusMode,
        Address = device.ModbusMode == ModbusConnectionMode.Rtu
            ? ConnectionAddressNormalizer.NormalizeSerialAddress(device.Address)
            : device.Address,
        Port = device.ModbusMode == ModbusConnectionMode.Rtu ? null : device.Port,
        ModbusBaudRate = device.ModbusBaudRate,
        ModbusDataBits = device.ModbusDataBits,
        ModbusParity = device.ModbusParity,
        ModbusStopBits = device.ModbusStopBits,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow
    };
/// <summary>
/// 声明设备通信连接的配置、共享与生命周期运行所需的配置项，并集中表达默认值及其业务用途。
/// </summary>

    private sealed record SerialConfiguration(
        int BaudRate,
        int DataBits,
        ModbusParity Parity,
        ModbusStopBits StopBits);
}
