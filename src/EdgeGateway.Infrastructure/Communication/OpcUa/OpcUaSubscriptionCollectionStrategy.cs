// 业务说明：本通信适配模块负责OPC UA 设备连接与订阅采集的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using System.Diagnostics;
using System.Threading.Channels;
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using Microsoft.Extensions.Logging;
using Opc.Ua;
using Opc.Ua.Client;
using Opc.Ua.Configuration;

namespace EdgeGateway.Infrastructure.Communication.OpcUa;

/// <summary>依据配置协议处理OPC UA 设备连接和订阅采集请求，并把外部结果转换为网关统一的业务结果。 原有设计说明：Subscribes to OPC UA variable nodes and publishes data-change notifications.</summary>
public sealed class OpcUaSubscriptionCollectionStrategy : ICollectionStrategy, ISubscriptionReader
{
    private static readonly object ApplicationContextLock = new();
    private static Task<OpcUaApplicationContext>? _applicationContextTask;

    private readonly ILogger<OpcUaSubscriptionCollectionStrategy> _logger;
    private readonly ITelemetryContext _telemetry;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly SemaphoreSlim _subscriptionGate = new(1, 1);
    private ISession? _session;
    private Subscription? _subscription;
    private Channel<CollectedData>? _updates;
    private Device? _device;
    private string _subscriptionSignature = string.Empty;
    private Dictionary<int, MonitoredItem> _monitoredItems = new();
    private OpcUaSubscriptionConfiguration _configuration = new();
    private int _keepAliveHealthy;

    public OpcUaSubscriptionCollectionStrategy(
        ILogger<OpcUaSubscriptionCollectionStrategy> logger,
        ITelemetryContext telemetry)
    {
        _logger = logger;
        _telemetry = telemetry;
    }

    public string ProtocolName => "OPC UA Subscription";
    public bool IsConnected => Volatile.Read(ref _session)?.Connected == true && Volatile.Read(ref _keepAliveHealthy) == 1;

    public async Task ConnectAsync(Device device, CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            await DisconnectCoreAsync();
            _device = device;
            _configuration = OpcUaSubscriptionConfiguration.Parse(device.Connection?.ConfigurationJson);
            _updates = Channel.CreateBounded<CollectedData>(new BoundedChannelOptions(4096)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            });

            var applicationContext = await GetApplicationContextAsync().WaitAsync(cancellationToken);
            var configuration = applicationContext.Configuration;
            var endpointDescription = await CoreClientUtils.SelectEndpointAsync(
                configuration,
                device.Address,
                _configuration.UseSecurity,
                _telemetry,
                cancellationToken) ?? throw new IOException("OPC UA 服务未提供符合安全设置的端点。");
            var endpoint = new ConfiguredEndpoint(null, endpointDescription, EndpointConfiguration.Create(configuration));
            IUserIdentity identity = string.IsNullOrWhiteSpace(_configuration.Username)
                ? new UserIdentity(new AnonymousIdentityToken())
                : new UserIdentity(_configuration.Username, System.Text.Encoding.UTF8.GetBytes(_configuration.Password ?? string.Empty));

            _session = await new DefaultSessionFactory(_telemetry).CreateAsync(
                configuration,
                endpoint,
                updateBeforeConnect: false,
                sessionName: $"Mobai-{device.Code}",
                sessionTimeout: 60_000,
                identity,
                preferredLocales: default,
                cancellationToken);

            _session.KeepAlive += OnKeepAlive;
            Volatile.Write(ref _keepAliveHealthy, 1);
            _logger.LogInformation("Connected OPC UA client for device {DeviceName} to {Endpoint}", device.Name, device.Address);
        }
        catch
        {
            await DisconnectCoreAsync();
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
        try { await DisconnectCoreAsync(); }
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
        var startedAt = Stopwatch.GetTimestamp();
        await EnsureSubscriptionAsync(dataPoints, cancellationToken);
        var channel = _updates ?? throw new IOException("OPC UA subscriber is not connected.");
        var allowedIds = dataPoints.Where(point => point.IsEnabled).Select(point => point.Id).ToHashSet();
        using var idleCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idleCancellation.CancelAfter(idleTimeout);
        var received = new Dictionary<int, CollectedData>();

        try
        {
            while (await channel.Reader.WaitToReadAsync(idleCancellation.Token))
            {
                while (channel.Reader.TryRead(out var update))
                    if (allowedIds.Contains(update.DataPointId))
                        received[update.DataPointId] = update;
                if (received.Count > 0) break;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Subscriptions can be quiet while the server is healthy. The timeout also
            // gives the runtime a chance to reconcile changed point definitions.
        }

        return CollectionResult.Create(
            received.Values.ToArray(),
            received.Count,
            IsConnected,
            Stopwatch.GetElapsedTime(startedAt));
    }

    public Task<object?> WriteAsync(DataPoint dataPoint, object? value, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("OPC UA subscription driver is read-only.");

    private async Task EnsureSubscriptionAsync(IReadOnlyList<DataPoint> points, CancellationToken cancellationToken)
    {
        var session = _session;
        if (session?.Connected != true)
            throw new IOException("OPC UA session is not connected.");

        var activePoints = points.Where(point => point.IsEnabled && !string.IsNullOrWhiteSpace(point.Address)).ToArray();
        var signature = string.Join('\n', activePoints
            .OrderBy(point => point.Id)
            .Select(point => $"{point.Id}|{point.Address}|{point.Tag}|{point.Name}|{point.Unit}"));

        await _subscriptionGate.WaitAsync(cancellationToken);
        try
        {
            if (_subscription is not null && string.Equals(signature, _subscriptionSignature, StringComparison.Ordinal))
                return;

            var subscription = _subscription;
            var items = _monitoredItems;
            if (subscription is null)
            {
                subscription = new Subscription(session.DefaultSubscription)
                {
                    PublishingInterval = Math.Clamp(_device?.PollingIntervalMs ?? 1000, 100, 60_000),
                    PublishingEnabled = true
                };
                items = new Dictionary<int, MonitoredItem>();
                _subscription = subscription;
                _monitoredItems = items;
                session.AddSubscription(subscription);
                await subscription.CreateAsync(cancellationToken);
            }
            else
            {
                foreach (var previous in items.ToArray())
                {
                    var current = activePoints.FirstOrDefault(point => point.Id == previous.Key);
                    if (current is not null && NodeId.Parse(current.Address.Trim()).Equals(previous.Value.StartNodeId))
                    {
                        previous.Value.Handle = current;
                        continue;
                    }
                    previous.Value.Notification -= OnMonitoredItemNotification;
                    subscription.RemoveItem(previous.Value);
                    items.Remove(previous.Key);
                }
            }

            foreach (var point in activePoints)
            {
                if (items.ContainsKey(point.Id)) continue;
                NodeId nodeId;
                try { nodeId = NodeId.Parse(point.Address.Trim()); }
                catch (Exception ex) when (ex is FormatException or ArgumentException)
                {
                    throw new InvalidOperationException($"点位“{point.Name}”的 OPC UA NodeId 格式无效：{point.Address}", ex);
                }

                var monitoredItem = new MonitoredItem(subscription.DefaultItem)
                {
                    StartNodeId = nodeId,
                    AttributeId = Attributes.Value,
                    DisplayName = point.Name,
                    SamplingInterval = Math.Clamp(_device?.PollingIntervalMs ?? 1000, 100, 60_000),
                    QueueSize = 10,
                    DiscardOldest = true
                };
                monitoredItem.Notification += OnMonitoredItemNotification;
                monitoredItem.Handle = point;
                subscription.AddItem(monitoredItem);
                items[point.Id] = monitoredItem;
            }

            if (subscription.Created)
                await subscription.ApplyChangesAsync(cancellationToken);

            _subscriptionSignature = signature;
            foreach (var item in items.Values.Where(item => item.Status.Error is not null))
                _logger.LogWarning("OPC UA subscription rejected node {NodeId}: {Status}", item.StartNodeId, item.Status.Error);
        }
        finally
        {
            _subscriptionGate.Release();
        }
    }

    private void OnMonitoredItemNotification(MonitoredItem item, MonitoredItemNotificationEventArgs args)
    {
        if (item.Handle is not DataPoint point || args.NotificationValue is not MonitoredItemNotification notification)
            return;

        var device = _device;
        var channel = _updates;
        if (device is null || channel is null) return;

        var value = notification.Value;
        var quality = StatusCode.IsBad(value.StatusCode)
            ? DataQuality.Bad
            : StatusCode.IsUncertain(value.StatusCode) ? DataQuality.Uncertain : DataQuality.Good;
        channel.Writer.TryWrite(new CollectedData
        {
            Tag = point.Tag,
            DataPointName = point.Name,
            DataPointId = point.Id,
            DeviceId = device.Id,
            DeviceName = device.Code,
            Value = value.Value,
            RawValue = value.Value,
            Unit = point.Unit,
            Quality = quality,
            Timestamp = value.SourceTimestamp == DateTime.MinValue ? DateTime.UtcNow : value.SourceTimestamp.ToUniversalTime(),
            ErrorMessage = quality == DataQuality.Good ? null : value.StatusCode.ToString()
        });
    }

    private void OnKeepAlive(ISession session, KeepAliveEventArgs args)
    {
        var healthy = ServiceResult.IsGood(args.Status);
        Volatile.Write(ref _keepAliveHealthy, healthy ? 1 : 0);
        if (!healthy)
            _logger.LogWarning("OPC UA keep-alive failed for device {DeviceName}: {Status}", _device?.Name, args.Status);
    }

    private async Task DisconnectCoreAsync()
    {
        var channel = _updates;
        _updates = null;
        channel?.Writer.TryComplete();

        var session = _session;
        _session = null;
        Volatile.Write(ref _keepAliveHealthy, 0);
        if (session is not null)
        {
            session.KeepAlive -= OnKeepAlive;
            try { await session.CloseAsync(); }
            catch (Exception ex) { _logger.LogDebug(ex, "Closing OPC UA session failed"); }
            session.Dispose();
        }

        _subscription = null;
        _subscriptionSignature = string.Empty;
        _monitoredItems = new Dictionary<int, MonitoredItem>();
        _device = null;
    }

    private Task<OpcUaApplicationContext> GetApplicationContextAsync()
    {
        lock (ApplicationContextLock)
            return _applicationContextTask ??= CreateApplicationContextAsync(_telemetry);
    }

    private static async Task<OpcUaApplicationContext> CreateApplicationContextAsync(ITelemetryContext telemetry)
    {
        var applicationName = "Mobai Edge Gateway";
        var pkiPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MobaiEdgeGateway",
            "pki");
        var ownPath = Path.Combine(pkiPath, "own");
        var trustedPath = Path.Combine(pkiPath, "trusted");
        var rejectedPath = Path.Combine(pkiPath, "rejected");
        Directory.CreateDirectory(ownPath);
        Directory.CreateDirectory(trustedPath);
        Directory.CreateDirectory(rejectedPath);

        var configuration = new ApplicationConfiguration(telemetry)
        {
            ApplicationName = applicationName,
            ApplicationUri = $"urn:{Utils.GetHostName()}:MobaiEdgeGateway",
            ProductUri = "urn:mobai:edge-gateway",
            ApplicationType = ApplicationType.Client,
            SecurityConfiguration = new SecurityConfiguration
            {
                ApplicationCertificate = new CertificateIdentifier
                {
                    StoreType = "Directory",
                    StorePath = ownPath,
                    SubjectName = "CN=Mobai Edge Gateway"
                },
                TrustedPeerCertificates = new CertificateTrustList { StoreType = "Directory", StorePath = trustedPath },
                RejectedCertificateStore = new CertificateStoreIdentifier { StoreType = "Directory", StorePath = rejectedPath },
                AutoAcceptUntrustedCertificates = false,
                AddAppCertToTrustedStore = false
            },
            TransportQuotas = new TransportQuotas { OperationTimeout = 15_000 },
            ClientConfiguration = new ClientConfiguration { DefaultSessionTimeout = 60_000 }
        };
        await configuration.ValidateAsync(ApplicationType.Client);

        var application = new ApplicationInstance(configuration, telemetry);
        if (!await application.CheckApplicationInstanceCertificatesAsync(silent: true))
            throw new InvalidOperationException("无法创建 OPC UA 客户端证书。");

        return new OpcUaApplicationContext(configuration, application);
    }
/// <summary>
/// 保存 OPC UA 客户端建立安全连接和创建会话所需的应用配置。
/// </summary>

    private sealed record OpcUaApplicationContext(ApplicationConfiguration Configuration, ApplicationInstance Instance);
}
