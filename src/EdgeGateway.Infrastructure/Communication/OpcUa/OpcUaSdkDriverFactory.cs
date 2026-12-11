// 业务说明：本通信适配模块负责OPC UA 设备连接与订阅采集的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using System.Globalization;
using System.Runtime.CompilerServices;
using EdgeGateway.Domain.Connections;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.DriverSdk;
using EdgeGateway.DriverSdk.Models;
using Microsoft.Extensions.Logging;
using Opc.Ua;

namespace EdgeGateway.Infrastructure.Communication.OpcUa;

/// <summary>负责OPC UA 设备连接和订阅采集相关能力，并保持网关内部接口和领域语义一致。 原有设计说明：Creates SDK sessions over the managed OPC UA subscription implementation.</summary>
public sealed class OpcUaSdkDriverFactory(ILoggerFactory loggerFactory, ITelemetryContext telemetry) : IDriverFactory
{
    public string DriverId => "opcua.client";

    public ValueTask<IDriverSession> CreateSessionAsync(
        DriverConnectionContext connection,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!int.TryParse(connection.InstanceId, NumberStyles.None, CultureInfo.InvariantCulture, out var deviceId))
            throw new ArgumentException("OPC UA 驱动实例 ID 必须是设备整数 ID。", nameof(connection));

        var domainConnection = new Connection
        {
            Protocol = CollectionProtocol.OpcUa,
            DriverId = DriverId,
            TimeoutMs = connection.Timeout is { } timeout ? (int)Math.Clamp(timeout.TotalMilliseconds, 100, 60000) : 15000,
            ConfigurationVersion = connection.ConfigurationVersion,
            ConfigurationJson = connection.ConfigurationJson,
            Address = connection.Address,
            Port = connection.Port
        };
        var device = new Device
        {
            Id = deviceId,
            Name = connection.InstanceId,
            Code = connection.InstanceId,
            Protocol = CollectionProtocol.OpcUa,
            DriverId = DriverId,
            Address = connection.Address,
            Port = connection.Port,
            Connection = domainConnection
        };
        var strategy = new OpcUaSubscriptionCollectionStrategy(
            loggerFactory.CreateLogger<OpcUaSubscriptionCollectionStrategy>(),
            telemetry);
        return ValueTask.FromResult<IDriverSession>(new OpcUaSdkDriverSession(device, strategy));
    }
}
/// <summary>
/// 维护 OPC UA 驱动会话，并提供节点读取、订阅和写入能力。
/// </summary>

internal sealed class OpcUaSdkDriverSession(Device device, OpcUaSubscriptionCollectionStrategy strategy)
    : IDriverSession, ISubscriptionReader
{
    public bool IsConnected => strategy.IsConnected;

    public Task ConnectAsync(CancellationToken cancellationToken = default) => strategy.ConnectAsync(device, cancellationToken);

    public Task DisconnectAsync(CancellationToken cancellationToken = default) => strategy.DisconnectAsync(cancellationToken);

    public async IAsyncEnumerable<DriverPointValue> ReadUpdatesAsync(
        IReadOnlyList<DriverDataPoint> dataPoints,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var points = dataPoints.Select(ToDomainPoint).ToArray();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = await strategy.ReadUpdatesAsync(points, TimeSpan.FromMilliseconds(250), cancellationToken)
                .ConfigureAwait(false);
            foreach (var sample in batch.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return new DriverPointValue(
                    sample.DataPointId.ToString(CultureInfo.InvariantCulture),
                    sample.Value,
                    sample.Quality switch
                    {
                        EdgeGateway.Application.Collection.Models.DataQuality.Good => DriverDataQuality.Good,
                        EdgeGateway.Application.Collection.Models.DataQuality.Uncertain => DriverDataQuality.Uncertain,
                        _ => DriverDataQuality.Bad
                    },
                    new DateTimeOffset(DateTime.SpecifyKind(sample.Timestamp, DateTimeKind.Utc)),
                    sample.ErrorMessage,
                    sample.RawValue,
                    sample.RawRegisters);
            }
        }
    }

    public ValueTask DisposeAsync() => new(strategy.DisconnectAsync(CancellationToken.None));

    private DataPoint ToDomainPoint(DriverDataPoint point)
    {
        if (!int.TryParse(point.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var pointId))
            throw new InvalidDataException($"OPC UA 点位 ID 无效：{point.Id}");

        return new DataPoint
        {
            Id = pointId,
            DeviceId = device.Id,
            Tag = point.Tag,
            Name = point.Name,
            Address = point.Address,
            Unit = point.Unit,
            IsEnabled = true,
            Device = device
        };
    }
}
