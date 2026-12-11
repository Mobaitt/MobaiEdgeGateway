using EdgeGateway.Domain.Connections;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Modbus;
using Microsoft.EntityFrameworkCore;

namespace EdgeGateway.Infrastructure.Persistence.Sqlite;

/// <summary>Backfills shared physical connection records without changing device or point identity.</summary>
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

    private sealed record SerialConfiguration(
        int BaudRate,
        int DataBits,
        ModbusParity Parity,
        ModbusStopBits StopBits);
}
