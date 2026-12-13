// 业务说明：本通信适配模块负责设备驱动能力、会话与宿主交互契约的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Domain.Connections;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Modbus;
using EdgeGateway.DriverSdk;
using EdgeGateway.DriverSdk.Models;
using EdgeGateway.Infrastructure.Communication.Conversion;
using ApplicationPollingReader = EdgeGateway.Application.Abstractions.Collection.IPollingReader;
using ApplicationSubscriptionReader = EdgeGateway.Application.Abstractions.Collection.ISubscriptionReader;

namespace EdgeGateway.Infrastructure.Communication.Drivers;

/// <summary>负责驱动能力、会话和宿主交互相关能力，并保持网关内部接口和领域语义一致。 原有设计说明：Bridges the protocol-neutral driver SDK into the existing application collection contract.</summary>
internal class DriverSdkCollectionStrategyAdapter : ICollectionStrategy
{
    protected readonly DriverDefinition Definition;
    private readonly IDriverFactory _factory;
    protected IDriverSession? Session;
    protected Device? Device;

    public DriverSdkCollectionStrategyAdapter(DriverDefinition definition, IDriverFactory factory)
    {
        Definition = definition;
        _factory = factory;
    }

    public string ProtocolName => Definition.Name;
    public bool IsConnected => Session?.IsConnected == true;

    public async Task ConnectAsync(Device device, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (Session?.IsConnected == true)
        {
            Device = device;
            return;
        }

        if (Session is { } previousSession)
        {
            Session = null;
            Device = null;
            try
            {
                await previousSession.DisconnectAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await previousSession.DisposeAsync().ConfigureAwait(false);
            }
        }

        var connection = device.Connection;
        var context = new DriverConnectionContext(
            device.Id.ToString(CultureInfo.InvariantCulture),
            connection?.Address ?? device.Address,
            connection?.Port ?? device.Port,
            connection?.ConfigurationVersion ?? Definition.ConfigurationVersion,
            BuildConnectionConfiguration(device, connection),
            connection is null ? null : TimeSpan.FromMilliseconds(connection.TimeoutMs));

        var session = await _factory.CreateSessionAsync(context, cancellationToken).ConfigureAwait(false);
        try
        {
            ValidateSessionCapabilities(session);
            await session.ConnectAsync(cancellationToken).ConfigureAwait(false);
            Session = session;
            Device = device;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        var session = Session;
        Session = null;
        Device = null;
        if (session is null)
            return;

        try
        {
            await session.DisconnectAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    public virtual async Task ReadAsync(
        IEnumerable<DataPoint> dataPoints,
        Func<CollectedData, Task> callback,
        CancellationToken cancellationToken = default)
    {
        var result = await ReadBatchAsync(dataPoints.ToArray(), cancellationToken).ConfigureAwait(false);
        foreach (var sample in result.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await callback(sample).ConfigureAwait(false);
        }
    }

    public async Task<CollectionResult> ReadBatchAsync(
        IReadOnlyList<DataPoint> dataPoints,
        CancellationToken cancellationToken = default)
    {
        var reader = GetSessionCapability<EdgeGateway.DriverSdk.IPollingReader>();
        var device = GetConnectedDevice();
        var pointMap = dataPoints.ToDictionary(point => point.Id.ToString(CultureInfo.InvariantCulture));
        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        var result = await reader.ReadAsync(dataPoints.Select(ToSdkPoint).ToArray(), cancellationToken)
            .ConfigureAwait(false);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var values = new List<CollectedData>(result.Values.Count);
        foreach (var value in result.Values)
        {
            if (!pointMap.TryGetValue(value.PointId, out var point))
                throw new InvalidDataException($"驱动 {Definition.Id} 返回了本次请求以外的点位 ID {value.PointId}。");
            if (!seen.Add(value.PointId))
                throw new InvalidDataException($"驱动 {Definition.Id} 对点位 ID {value.PointId} 返回了重复结果。");

            values.Add(new CollectedData
            {
                Tag = point.Tag,
                DataPointName = point.Name,
                DataPointId = point.Id,
                DeviceId = device.Id,
                DeviceName = device.Code,
                Value = value.Value,
                // 驱动没有提供原始值时保留 null；控制回读不能把工程值冒充成协议原始值。
                RawValue = value.RawValue,
                RawRegisters = value.RawRegisters?.ToArray(),
                ErrorMessage = value.ErrorMessage,
                Unit = point.Unit,
                Quality = MapQuality(value.Quality),
                Timestamp = value.Timestamp.UtcDateTime,
                ReadBatchSize = result.RequestedCount
            });
        }

        return CollectionResult.Create(
            values,
            dataPoints.Count,
            result.ConnectionHealthy && IsConnected,
            result.Duration > TimeSpan.Zero ? result.Duration : System.Diagnostics.Stopwatch.GetElapsedTime(startedAt));
    }

    public async Task<object?> WriteAsync(
        DataPoint dataPoint,
        object? value,
        CancellationToken cancellationToken = default)
    {
        var writer = GetSessionCapability<IDataPointWriter>();
        GetConnectedDevice();
        var normalized = DataPointWriteValueConverter.Normalize(dataPoint, value);
        var result = await writer.WriteAsync(ToSdkPoint(dataPoint), normalized, cancellationToken).ConfigureAwait(false);
        if (!result.ProtocolAcknowledged)
            throw new IOException(result.ErrorMessage ?? $"驱动 {Definition.Id} 未确认点位 {dataPoint.Tag} 的写入。");

        return result.ReadbackValue ?? normalized;
    }

    public async ValueTask DisposeAsync() => await DisconnectAsync(CancellationToken.None).ConfigureAwait(false);

    protected TCapability GetSessionCapability<TCapability>() where TCapability : class
    {
        if (Session is not TCapability capability)
            throw new NotSupportedException($"驱动 {Definition.Id} 未实现 SDK 能力 {typeof(TCapability).Name}。");
        return capability;
    }

    protected Device GetConnectedDevice() => Session?.IsConnected == true && Device is not null
        ? Device
        : throw new InvalidOperationException("设备尚未连接，请先调用 ConnectAsync。");

    protected DriverDataPoint ToSdkPoint(DataPoint point) => new(
        point.Id.ToString(CultureInfo.InvariantCulture),
        point.Tag,
        point.Name,
        point.Address,
        point.DataType.ToString(),
        point.Unit,
        Definition.ProtocolId == "modbus"
            ? JsonSerializer.Serialize(new
            {
                modbus = new
                {
                    slaveId = point.ModbusSlaveId ?? 1,
                    byteOrder = point.ModbusByteOrder?.ToString(),
                    registerLength = point.RegisterLength,
                    scale = point.Scale,
                    offset = point.Offset
                }
            })
            : "{}");

    private void ValidateSessionCapabilities(IDriverSession session)
    {
        var capabilities = Definition.Capabilities;
        var supportsPolling = session is EdgeGateway.DriverSdk.IPollingReader;
        var supportsSubscription = session is EdgeGateway.DriverSdk.ISubscriptionReader;

        if (capabilities.HasFlag(DriverCapabilities.Polling) && !supportsPolling)
            throw new InvalidOperationException($"驱动 {Definition.Id} 声明支持轮询，但 SDK 会话未实现 IPollingReader。");
        if (capabilities.HasFlag(DriverCapabilities.Subscription) && !supportsSubscription)
            throw new InvalidOperationException($"驱动 {Definition.Id} 声明支持订阅，但 SDK 会话未实现 ISubscriptionReader。");
        if (capabilities.HasFlag(DriverCapabilities.Read) && !supportsPolling && !supportsSubscription)
            throw new InvalidOperationException($"驱动 {Definition.Id} 声明支持读取，但 SDK 会话未实现读取能力接口。");
        if (capabilities.HasFlag(DriverCapabilities.Write) && session is not IDataPointWriter)
            throw new InvalidOperationException($"驱动 {Definition.Id} 声明支持写入，但 SDK 会话未实现 IDataPointWriter。");
    }

    private string BuildConnectionConfiguration(Device device, Connection? connection)
    {
        var configuration = connection?.ConfigurationJson ?? "{}";
        if (Definition.ProtocolId != "modbus")
            return configuration;

        var root = JsonNode.Parse(configuration) as JsonObject ?? new JsonObject();
        root["$gatewayTransport"] = JsonSerializer.SerializeToNode(new
        {
            deviceName = device.Name,
            deviceCode = device.Code,
            connectionId = connection?.Id ?? device.ConnectionId ?? 0,
            mode = (connection?.ModbusMode ?? device.ModbusMode).ToString(),
            baudRate = connection?.ModbusBaudRate ?? device.ModbusBaudRate,
            dataBits = connection?.ModbusDataBits ?? device.ModbusDataBits,
            parity = (connection?.ModbusParity ?? device.ModbusParity).ToString(),
            stopBits = (connection?.ModbusStopBits ?? device.ModbusStopBits).ToString()
        });
        return root.ToJsonString();
    }

    private static DataQuality MapQuality(DriverDataQuality quality) => quality switch
    {
        DriverDataQuality.Good => DataQuality.Good,
        DriverDataQuality.Uncertain => DataQuality.Uncertain,
        DriverDataQuality.Bad => DataQuality.Bad,
        _ => DataQuality.Bad
    };
}
/// <summary>
/// 将驱动 SDK 的轮询读取接口适配为网关统一的设备采集策略。
/// </summary>

internal sealed class DriverSdkPollingCollectionStrategyAdapter(DriverDefinition definition, IDriverFactory factory)
    : DriverSdkCollectionStrategyAdapter(definition, factory), ApplicationPollingReader;
/// <summary>
/// 将驱动 SDK 的订阅接口适配为网关统一的设备采集策略。
/// </summary>

internal sealed class DriverSdkSubscriptionCollectionStrategyAdapter(DriverDefinition definition, IDriverFactory factory)
    : DriverSdkCollectionStrategyAdapter(definition, factory), ApplicationSubscriptionReader
{
    public async Task<CollectionResult> ReadUpdatesAsync(
        IReadOnlyList<DataPoint> dataPoints,
        TimeSpan idleTimeout,
        CancellationToken cancellationToken = default)
    {
        var reader = GetSessionCapability<EdgeGateway.DriverSdk.ISubscriptionReader>();
        var device = GetConnectedDevice();
        var pointMap = dataPoints.ToDictionary(point => point.Id.ToString(CultureInfo.InvariantCulture));
        var received = new Dictionary<int, CollectedData>();
        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        using var idleCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idleCancellation.CancelAfter(idleTimeout);

        try
        {
            await foreach (var update in reader.ReadUpdatesAsync(dataPoints.Select(ToSdkPoint).ToArray(), idleCancellation.Token)
                               .WithCancellation(idleCancellation.Token).ConfigureAwait(false))
            {
                if (!pointMap.TryGetValue(update.PointId, out var point))
                    throw new InvalidDataException($"驱动 {Definition.Id} 推送了未请求的点位 ID {update.PointId}。");

                received[point.Id] = new CollectedData
                {
                    Tag = point.Tag,
                    DataPointName = point.Name,
                    DataPointId = point.Id,
                    DeviceId = device.Id,
                    DeviceName = device.Code,
                    Value = update.Value,
                    // 推送驱动未上报原始值时保留 null，由控制确认流程按 Unknown 安全处理。
                    RawValue = update.RawValue,
                    RawRegisters = update.RawRegisters?.ToArray(),
                    ErrorMessage = update.ErrorMessage,
                    Unit = point.Unit,
                    Quality = update.Quality switch
                    {
                        DriverDataQuality.Good => DataQuality.Good,
                        DriverDataQuality.Uncertain => DataQuality.Uncertain,
                        _ => DataQuality.Bad
                    },
                    Timestamp = update.Timestamp.UtcDateTime
                };
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // An idle subscription is healthy; timeout lets the runtime refresh point configuration.
        }

        var values = received.Values.ToArray();
        return CollectionResult.Create(
            values,
            values.Length,
            IsConnected,
            System.Diagnostics.Stopwatch.GetElapsedTime(startedAt));
    }

    public override async Task ReadAsync(
        IEnumerable<DataPoint> dataPoints,
        Func<CollectedData, Task> callback,
        CancellationToken cancellationToken = default)
    {
        var result = await ReadUpdatesAsync(dataPoints.ToArray(), TimeSpan.FromSeconds(1), cancellationToken)
            .ConfigureAwait(false);
        foreach (var sample in result.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await callback(sample).ConfigureAwait(false);
        }
    }
}
