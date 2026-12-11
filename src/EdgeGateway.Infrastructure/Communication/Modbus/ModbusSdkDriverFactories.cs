// 业务说明：本通信适配模块负责Modbus 点位地址、寄存器读写与设备连接的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using System.Globalization;
using System.Text.Json;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Configuration;
using EdgeGateway.Domain.Connections;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Modbus;
using EdgeGateway.DriverSdk;
using EdgeGateway.DriverSdk.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EdgeGateway.Infrastructure.Communication.Modbus;

/// <summary>负责Modbus 设备连接、点位读写和地址映射相关能力，并保持网关内部接口和领域语义一致。 原有设计说明：Compatibility bridge that exposes the existing managed Modbus implementation through DriverSdk.</summary>
public abstract class ModbusDriverFactoryBase(
    string driverId,
    ModbusConnectionMode expectedMode,
    ILoggerFactory loggerFactory,
    IOptions<GatewayOptions> options,
    ModbusConnectionRuntime connectionRuntime) : IDriverFactory
{
    public string DriverId => driverId;

    public ValueTask<IDriverSession> CreateSessionAsync(
        DriverConnectionContext connection,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var device = CreateDevice(connection, driverId, expectedMode);
        var strategy = new ModbusCollectionStrategy(
            loggerFactory.CreateLogger<ModbusCollectionStrategy>(),
            options,
            connectionRuntime);
        return ValueTask.FromResult<IDriverSession>(new ModbusSdkDriverSession(device, strategy));
    }

    private static Device CreateDevice(
        DriverConnectionContext context,
        string driverId,
        ModbusConnectionMode expectedMode)
    {
        if (!int.TryParse(context.InstanceId, NumberStyles.None, CultureInfo.InvariantCulture, out var deviceId))
            throw new ArgumentException("Modbus 驱动实例 ID 必须是设备整数 ID。", nameof(context));

        using var document = JsonDocument.Parse(context.ConfigurationJson);
        if (!document.RootElement.TryGetProperty("$gatewayTransport", out var transport))
            throw new ArgumentException("Modbus SDK 配置缺少网关传输参数。", nameof(context));

        var mode = ParseEnum(transport, "mode", ModbusConnectionMode.Tcp);
        if (mode != expectedMode)
            throw new InvalidOperationException($"驱动 {driverId} 不能处理 {mode} 模式的 Modbus 连接。");

        var connectionId = ReadInt32(transport, "connectionId", 0);
        var deviceName = ReadString(transport, "deviceName", context.InstanceId);
        var deviceCode = ReadString(transport, "deviceCode", context.InstanceId);
        var connection = new Connection
        {
            Id = connectionId,
            Name = deviceName,
            Protocol = CollectionProtocol.Modbus,
            DriverId = driverId,
            IsEnabled = true,
            TimeoutMs = context.Timeout is { } timeout
                ? (int)Math.Clamp(timeout.TotalMilliseconds, 100, 60000)
                : 5000,
            ConfigurationVersion = context.ConfigurationVersion,
            ConfigurationJson = context.ConfigurationJson,
            ModbusMode = mode,
            Address = context.Address,
            Port = context.Port,
            ModbusBaudRate = ReadInt32(transport, "baudRate", 9600),
            ModbusDataBits = ReadInt32(transport, "dataBits", 8),
            ModbusParity = ParseEnum(transport, "parity", ModbusParity.None),
            ModbusStopBits = ParseEnum(transport, "stopBits", ModbusStopBits.One)
        };

        return new Device
        {
            Id = deviceId,
            Name = deviceName,
            Code = deviceCode,
            Protocol = CollectionProtocol.Modbus,
            DriverId = driverId,
            Address = context.Address,
            Port = context.Port,
            ModbusMode = connection.ModbusMode,
            ModbusBaudRate = connection.ModbusBaudRate,
            ModbusDataBits = connection.ModbusDataBits,
            ModbusParity = connection.ModbusParity,
            ModbusStopBits = connection.ModbusStopBits,
            ConnectionId = connectionId > 0 ? connectionId : null,
            Connection = connection
        };
    }

    private static int ReadInt32(JsonElement element, string property, int fallback) =>
        element.TryGetProperty(property, out var value) && value.TryGetInt32(out var parsed) ? parsed : fallback;

    private static string ReadString(JsonElement element, string property, string fallback) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? fallback
            : fallback;

    private static TEnum ParseEnum<TEnum>(JsonElement element, string property, TEnum fallback)
        where TEnum : struct, Enum =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String &&
        Enum.TryParse<TEnum>(value.GetString(), ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : fallback;
}
/// <summary>
/// 根据设备连接配置创建 Modbus TCP 驱动会话。
/// </summary>

public sealed class ModbusTcpDriverFactory(
    ILoggerFactory loggerFactory,
    IOptions<GatewayOptions> options,
    ModbusConnectionRuntime connectionRuntime)
    : ModbusDriverFactoryBase("modbus.tcp", ModbusConnectionMode.Tcp, loggerFactory, options, connectionRuntime);
/// <summary>
/// 根据串口参数创建 Modbus RTU 驱动会话。
/// </summary>

public sealed class ModbusRtuDriverFactory(
    ILoggerFactory loggerFactory,
    IOptions<GatewayOptions> options,
    ModbusConnectionRuntime connectionRuntime)
    : ModbusDriverFactoryBase("modbus.rtu", ModbusConnectionMode.Rtu, loggerFactory, options, connectionRuntime);
/// <summary>
/// 在统一驱动 SDK 会话中组合 Modbus 连接、点位读取、订阅和写入能力。
/// </summary>

internal sealed class ModbusSdkDriverSession(Device device, ModbusCollectionStrategy strategy)
    : IDriverSession, IPollingReader, IDataPointWriter
{
    public bool IsConnected => strategy.IsConnected;

    public Task ConnectAsync(CancellationToken cancellationToken = default) => strategy.ConnectAsync(device, cancellationToken);

    public Task DisconnectAsync(CancellationToken cancellationToken = default) => strategy.DisconnectAsync(cancellationToken);

    public async Task<DriverReadResult> ReadAsync(
        IReadOnlyList<DriverDataPoint> dataPoints,
        CancellationToken cancellationToken = default)
    {
        var domainPoints = dataPoints.Select(ToDomainPoint).ToArray();
        foreach (var point in domainPoints)
            point.Device = device;

        var result = await strategy.ReadBatchAsync(domainPoints, cancellationToken).ConfigureAwait(false);
        var values = result.Values.Select(sample => new DriverPointValue(
            sample.DataPointId.ToString(CultureInfo.InvariantCulture),
            sample.Value,
            ToSdkQuality(sample.Quality),
            new DateTimeOffset(DateTime.SpecifyKind(sample.Timestamp, DateTimeKind.Utc)),
            sample.ErrorMessage,
            sample.RawValue,
            sample.RawRegisters)).ToArray();

        return new DriverReadResult(values, result.RequestedCount, result.ConnectionHealthy, result.Duration);
    }

    public async Task<DriverWriteResult> WriteAsync(
        DriverDataPoint dataPoint,
        object? targetValue,
        CancellationToken cancellationToken = default)
    {
        var point = ToDomainPoint(dataPoint);
        point.Device = device;
        await strategy.WriteAsync(point, targetValue, cancellationToken).ConfigureAwait(false);
        return new DriverWriteResult(ProtocolAcknowledged: true, ReadbackValue: null);
    }

    public async ValueTask DisposeAsync() => await strategy.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);

    private DataPoint ToDomainPoint(DriverDataPoint point)
    {
        if (!int.TryParse(point.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var pointId))
            throw new InvalidDataException($"Modbus 点位 ID 无效：{point.Id}");
        if (!Enum.TryParse<DataValueType>(point.DataType, ignoreCase: true, out var dataType))
            throw new InvalidDataException($"Modbus 点位 {point.Tag} 的数据类型无效：{point.DataType}");

        var settings = ParsePointSettings(point.ConfigurationJson);
        return new DataPoint
        {
            Id = pointId,
            DeviceId = device.Id,
            Name = point.Name,
            Tag = point.Tag,
            Address = point.Address,
            DataType = dataType,
            Unit = point.Unit,
            ModbusSlaveId = settings.SlaveId,
            ModbusByteOrder = settings.ByteOrder,
            RegisterLength = settings.RegisterLength,
            Scale = settings.Scale,
            Offset = settings.Offset
        };
    }

    private static ModbusPointSettings ParsePointSettings(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("modbus", out var settings))
            return new ModbusPointSettings();

        var slaveId = settings.TryGetProperty("slaveId", out var slave) && slave.TryGetByte(out var parsedSlave)
            ? parsedSlave
            : (byte)1;
        var registerLength = settings.TryGetProperty("registerLength", out var length) && length.TryGetByte(out var parsedLength)
            ? parsedLength
            : (byte)1;
        var scale = settings.TryGetProperty("scale", out var scaleValue) && scaleValue.TryGetDouble(out var parsedScale)
            ? parsedScale
            : 1d;
        var offset = settings.TryGetProperty("offset", out var offsetValue) && offsetValue.TryGetDouble(out var parsedOffset)
            ? parsedOffset
            : 0d;
        ModbusByteOrder? byteOrder = settings.TryGetProperty("byteOrder", out var byteOrderValue) &&
            byteOrderValue.ValueKind == JsonValueKind.String &&
            Enum.TryParse<ModbusByteOrder>(byteOrderValue.GetString(), ignoreCase: true, out var parsedOrder)
            ? parsedOrder
            : null;

        return new ModbusPointSettings(slaveId, byteOrder, registerLength, scale, offset);
    }

    private static DriverDataQuality ToSdkQuality(DataQuality quality) => quality switch
    {
        DataQuality.Good => DriverDataQuality.Good,
        DataQuality.Uncertain => DriverDataQuality.Uncertain,
        _ => DriverDataQuality.Bad
    };
/// <summary>
/// 保存单个 Modbus 点位的站号、功能码和地址解析结果，供驱动执行读写。
/// </summary>

    private sealed record ModbusPointSettings(
        byte? SlaveId = 1,
        ModbusByteOrder? ByteOrder = null,
        byte RegisterLength = 1,
        double Scale = 1,
        double Offset = 0);
}
