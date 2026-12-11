// 业务说明：本通信适配模块负责MQTT 连接、订阅采集与遥测发送的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using System.Text.Json;
using System.Threading.Channels;
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Domain.Connections;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Protocol;

namespace EdgeGateway.Infrastructure.Communication.Mqtt;

/// <summary>依据配置协议处理MQTT 连接、订阅和遥测发布请求，并把外部结果转换为网关统一的业务结果。 原有设计说明：Receives tagged telemetry from one MQTT topic per logical device.</summary>
public sealed class MqttSubscriptionCollectionStrategy : ICollectionStrategy, ISubscriptionReader
{
    private readonly ILogger<MqttSubscriptionCollectionStrategy> _logger;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private IMqttClient? _client;
    private Channel<CollectedData>? _updates;
    private Device? _device;
    private MqttSubscriptionConfiguration _configuration = new();
    private IReadOnlyDictionary<string, DataPoint[]> _pointsByIdentifier = new Dictionary<string, DataPoint[]>(StringComparer.OrdinalIgnoreCase);

    public MqttSubscriptionCollectionStrategy(ILogger<MqttSubscriptionCollectionStrategy> logger) => _logger = logger;

    public string ProtocolName => "MQTT Subscription";
    public bool IsConnected => Volatile.Read(ref _client)?.IsConnected == true;

    public async Task ConnectAsync(Device device, CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            await DisconnectCoreAsync(cancellationToken);
            var connection = device.Connection;
            _configuration = MqttSubscriptionConfiguration.Parse(connection?.ConfigurationJson);
            var endpoint = ParseEndpoint(device.Address, device.Port, _configuration.UseTls);
            _device = device;
            _pointsByIdentifier = CreatePointMap(device.DataPoints);
            _updates = Channel.CreateBounded<CollectedData>(new BoundedChannelOptions(4096)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false
            });

            var clientId = string.IsNullOrWhiteSpace(_configuration.ClientId)
                ? $"edge-sub-{device.Id}-{Guid.NewGuid():N}"
                : _configuration.ClientId;
            var options = new MqttClientOptionsBuilder()
                .WithTcpServer(endpoint.Host, endpoint.Port)
                .WithClientId(clientId)
                .WithTimeout(TimeSpan.FromSeconds(10));
            if (!string.IsNullOrWhiteSpace(_configuration.Username))
                options.WithCredentials(_configuration.Username, _configuration.Password);
            if (endpoint.UseTls)
                options.WithTlsOptions(tls => tls.UseTls());

            _client = new MqttFactory().CreateMqttClient();
            _client.ApplicationMessageReceivedAsync += HandleMessageAsync;
            await _client.ConnectAsync(options.Build(), cancellationToken);
            await _client.SubscribeAsync(
                new MqttTopicFilterBuilder()
                    .WithTopic(_configuration.Topic)
                    .WithQualityOfServiceLevel((MqttQualityOfServiceLevel)_configuration.Qos)
                    .Build(),
                cancellationToken);

            _logger.LogInformation("MQTT subscriber for device {DeviceName} subscribed to {Topic}", device.Name, _configuration.Topic);
        }
        catch
        {
            await DisconnectCoreAsync(CancellationToken.None);
            throw;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken);
        try { await DisconnectCoreAsync(cancellationToken); }
        finally { _lifecycle.Release(); }
    }

    public async Task ReadAsync(
        IEnumerable<DataPoint> dataPoints,
        Func<CollectedData, Task> callback,
        CancellationToken cancellationToken = default)
    {
        var result = await ReadUpdatesAsync(dataPoints.ToArray(), TimeSpan.FromSeconds(1), cancellationToken);
        foreach (var update in result.Values)
            await callback(update);
    }

    public async Task<CollectionResult> ReadUpdatesAsync(
        IReadOnlyList<DataPoint> dataPoints,
        TimeSpan idleTimeout,
        CancellationToken cancellationToken = default)
    {
        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        var channel = _updates ?? throw new IOException("MQTT subscriber is not connected.");
        var allowedIds = dataPoints.Select(point => point.Id).ToHashSet();
        Volatile.Write(ref _pointsByIdentifier, CreatePointMap(dataPoints));

        using var idleCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idleCancellation.CancelAfter(idleTimeout);
        var received = new Dictionary<int, CollectedData>();
        try
        {
            while (await channel.Reader.WaitToReadAsync(idleCancellation.Token))
            {
                while (channel.Reader.TryRead(out var update))
                {
                    if (allowedIds.Contains(update.DataPointId))
                        received[update.DataPointId] = update;
                }

                if (received.Count > 0)
                    break;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // An idle subscriber is healthy; the runtime uses this heartbeat to notice point edits.
        }

        return CollectionResult.Create(
            received.Values.ToArray(),
            received.Count,
            IsConnected,
            System.Diagnostics.Stopwatch.GetElapsedTime(startedAt));
    }

    public Task<object?> WriteAsync(DataPoint dataPoint, object? value, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("MQTT subscription drivers are read-only.");

    private async Task HandleMessageAsync(MqttApplicationMessageReceivedEventArgs args)
    {
        var channel = _updates;
        var device = _device;
        if (channel is null || device is null)
            return;

        try
        {
            var payload = args.ApplicationMessage.PayloadSegment;
            using var document = JsonDocument.Parse(payload.AsMemory());
            var points = Volatile.Read(ref _pointsByIdentifier);
            var samples = ParseSamples(document.RootElement, points, device);
            foreach (var sample in samples)
                await channel.Writer.WriteAsync(sample);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Ignoring invalid MQTT telemetry JSON from topic {Topic}", args.ApplicationMessage.Topic);
        }
        catch (ChannelClosedException)
        {
            // Connection teardown may race a final broker callback.
        }
    }

    private static IReadOnlyList<CollectedData> ParseSamples(
        JsonElement root,
        IReadOnlyDictionary<string, DataPoint[]> pointsByIdentifier,
        Device device)
    {
        var samples = new Dictionary<int, CollectedData>();
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("value", out var value)) continue;
                var identifier = ReadString(item, "name") ?? ReadString(item, "tag") ?? ReadString(item, "address");
                if (!string.IsNullOrWhiteSpace(identifier))
                    AddSamples(samples, pointsByIdentifier, identifier, value, device, ReadQuality(item));
            }
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in root.EnumerateObject())
                AddSamples(samples, pointsByIdentifier, property.Name, property.Value, device);
        }
        else if (pointsByIdentifier.Values.SelectMany(points => points).DistinctBy(point => point.Id).Take(2).Count() == 1)
        {
            var point = pointsByIdentifier.Values.SelectMany(points => points).First();
            AddSample(samples, point, root, device);
        }

        return samples.Values.ToArray();
    }

    private static void AddSamples(
        IDictionary<int, CollectedData> samples,
        IReadOnlyDictionary<string, DataPoint[]> pointsByIdentifier,
        string identifier,
        JsonElement value,
        Device device,
        DataQuality? quality = null)
    {
        if (!pointsByIdentifier.TryGetValue(identifier, out var points)) return;
        foreach (var point in points)
            AddSample(samples, point, value, device, quality);
    }

    private static void AddSample(
        IDictionary<int, CollectedData> samples,
        DataPoint point,
        JsonElement value,
        Device device,
        DataQuality? quality = null)
    {
        samples[point.Id] = new CollectedData
        {
            Tag = point.Tag,
            DataPointName = point.Name,
            DataPointId = point.Id,
            DeviceId = device.Id,
            DeviceName = device.Code,
            Value = ConvertJsonValue(value),
            Unit = point.Unit,
            Quality = value.ValueKind == JsonValueKind.Null ? DataQuality.Bad : quality ?? DataQuality.Good,
            Timestamp = DateTime.UtcNow
        };
    }

    private static object? ConvertJsonValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number when value.TryGetInt64(out var integer) => integer,
        JsonValueKind.Number when value.TryGetDouble(out var number) => number,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => value.GetRawText()
    };

    private static string? ReadString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static DataQuality? ReadQuality(JsonElement element)
    {
        var quality = ReadString(element, "quality");
        return Enum.TryParse<DataQuality>(quality, true, out var parsed) ? parsed : null;
    }

    private static IReadOnlyDictionary<string, DataPoint[]> CreatePointMap(IEnumerable<DataPoint> points)
    {
        var map = new Dictionary<string, List<DataPoint>>(StringComparer.OrdinalIgnoreCase);
        foreach (var point in points.Where(point => point.IsEnabled))
        {
            foreach (var key in new[] { point.Tag, point.Address }.Where(key => !string.IsNullOrWhiteSpace(key)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!map.TryGetValue(key, out var entries)) map[key] = entries = new List<DataPoint>();
                if (entries.All(entry => entry.Id != point.Id)) entries.Add(point);
            }
        }
        return map.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray(), StringComparer.OrdinalIgnoreCase);
    }

    private static (string Host, int Port, bool UseTls) ParseEndpoint(string address, int? port, bool configuredTls)
    {
        var endpoint = address.Contains("://", StringComparison.Ordinal) ? address : $"mqtt://{address}";
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "mqtt" && uri.Scheme != "mqtts") ||
            string.IsNullOrWhiteSpace(uri.Host) || uri.AbsolutePath != "/" ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.UserInfo))
            throw new ArgumentException("MQTT 地址应为主机名、IP 地址或 mqtt(s)://host 格式。");

        var useTls = configuredTls || uri.Scheme == "mqtts";
        var endpointPort = port ?? (!uri.IsDefaultPort ? uri.Port : useTls ? 8883 : 1883);
        return (uri.Host, endpointPort, useTls);
    }

    private async Task DisconnectCoreAsync(CancellationToken cancellationToken)
    {
        var client = _client;
        _client = null;
        if (client is not null)
        {
            client.ApplicationMessageReceivedAsync -= HandleMessageAsync;
            try
            {
                if (client.IsConnected)
                    await client.DisconnectAsync(new MqttClientDisconnectOptions(), cancellationToken);
            }
            finally { client.Dispose(); }
        }

        _updates?.Writer.TryComplete();
        _updates = null;
        _device = null;
        _pointsByIdentifier = new Dictionary<string, DataPoint[]>(StringComparer.OrdinalIgnoreCase);
    }
}
