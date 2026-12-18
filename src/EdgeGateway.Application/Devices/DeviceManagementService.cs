// 业务说明：本应用模块编排设备配置、运行状态与生命周期的业务流程，集中执行规则校验并通过抽象接口调用运行能力。
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Common.Concurrency;
using EdgeGateway.Application.DataPoints;
using EdgeGateway.Application.Exceptions;
using EdgeGateway.Application.Sending;
using EdgeGateway.Domain.Channels;
using EdgeGateway.Domain.Connections;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Modbus;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EdgeGateway.Application.Devices;

/// <summary>
/// 设备管理服务 - 封装设备 CRUD 及数据点管理的业务逻辑
/// </summary>
public class DeviceManagementService
{
    private static readonly AsyncKeyedLock<int> ChannelMutationLocks = new();
    private const int MaximumAutomaticChannelAttempts = 8;
    private readonly IDeviceRepository _deviceRepo;
    private readonly IDataPointRepository _dataPointRepo;
    private readonly IChannelRepository _channelRepo;
    private readonly IChannelMappingRepository _mappingRepo;
    private readonly IDataCollectionRuntime _collectionService;
    private readonly DataSendService _sendService;
    private readonly ILogger<DeviceManagementService> _logger;

    public DeviceManagementService(
        IDeviceRepository deviceRepo,
        IDataPointRepository dataPointRepo,
        IChannelRepository channelRepo,
        IChannelMappingRepository mappingRepo,
        IDataCollectionRuntime collectionService,
        DataSendService sendService,
        ILogger<DeviceManagementService> logger)
    {
        _deviceRepo         = deviceRepo;
        _dataPointRepo      = dataPointRepo;
        _channelRepo        = channelRepo;
        _mappingRepo        = mappingRepo;
        _collectionService  = collectionService;
        _sendService        = sendService;
        _logger             = logger;
    }

    // ==================== 设备管理 ====================

    /// <summary>获取所有设备（含数据点）</summary>
    public Task<IEnumerable<Device>> GetAllDevicesAsync() =>
        _deviceRepo.GetAllAsync();

    /// <summary>获取单个设备详情</summary>
    public Task<Device?> GetDeviceAsync(int id) =>
        _deviceRepo.GetByIdAsync(id);

    /// <summary>新增设备</summary>
    public async Task<Device> CreateDeviceAsync(Device device, string? driverConfigurationJson = null)
    {
        // 验证设备编码唯一性
        var existingDevices = await _deviceRepo.GetAllAsync();
        if (existingDevices.Any(d => d.Code == device.Code))
        {
            throw new InvalidOperationException($"设备编码 '{device.Code}' 已存在，请使用其他编码");
        }

        ResolveConnection(device, existingDevices, excludedDeviceId: null, driverConfigurationJson);

        var created = await _deviceRepo.AddAsync(device);
        _logger.LogInformation("新增设备成功：{DeviceName} (ID={Id})", created.Name, created.Id);
        return created;
    }

    /// <summary>更新设备信息</summary>
    public async Task UpdateDeviceAsync(
        Device device,
        string? driverConfigurationJson = null,
        CancellationToken cancellationToken = default,
        IDisposable? mutationOperation = null)
    {
        var ownsMutation = mutationOperation is null;
        using var ownedMutation = ownsMutation ? await _collectionService.BeginDeviceMutationAsync(device.Id, cancellationToken) : null;
        var activeMutation = mutationOperation ?? ownedMutation!;
        var previousDevice = await _deviceRepo.GetFreshByIdAsync(device.Id, cancellationToken);
        var previousConnectionFingerprint = previousDevice is null ? null : ControlConnectionFingerprint.Compute(previousDevice);
        // 验证设备编码唯一性（排除当前设备）
        var existingDevices = await _deviceRepo.GetAllAsync();
        if (existingDevices.Any(d => d.Code == device.Code && d.Id != device.Id))
        {
            throw new InvalidOperationException($"设备编码 '{device.Code}' 已存在，请使用其他编码");
        }

        ResolveConnection(device, existingDevices, device.Id, driverConfigurationJson);

        var controlTargetChanged = previousConnectionFingerprint is not null &&
                                !string.Equals(previousConnectionFingerprint,
                                    ControlConnectionFingerprint.Compute(device), StringComparison.Ordinal);

        if (controlTargetChanged)
        {
            // 物理连接或启停状态变化后，原来的允许控制开关必须显式重新开启。
            var affectedPoints = await _dataPointRepo.GetByDeviceIdAsync(device.Id);
            foreach (var point in affectedPoints)
            {
                point.ControlPolicyVersion = checked(point.ControlPolicyVersion + 1);
                point.IsControllable = false;
            }
        }
        // DeviceRepository 与 DataPointRepository 共用同一 DbContext；一次 SaveChanges 原子提交设备和授权失效。
        await _deviceRepo.UpdateAsync(device);
        if (device.IsEnabled)
            await _collectionService.ReloadDeviceAsync(device.Id, cancellationToken, activeMutation);
        else
            await _collectionService.StopDeviceAsync(device.Id, cancellationToken, activeMutation);
        _logger.LogInformation("更新设备：{DeviceName} (ID={Id})", device.Name, device.Id);
    }

    private static void ResolveConnection(Device device, IEnumerable<Device> existingDevices, int? excludedDeviceId, string? driverConfigurationJson)
    {
        device.DriverId = device.Protocol switch
        {
            CollectionProtocol.Simulator => "simulator",
            CollectionProtocol.Modbus when device.ModbusMode == ModbusConnectionMode.Rtu => "modbus.rtu",
            CollectionProtocol.Modbus => "modbus.tcp",
            CollectionProtocol.OpcUa => "opcua.client",
            CollectionProtocol.S7 => "s7.client",
            CollectionProtocol.Mqtt => "mqtt.client",
            _ => string.Empty
        };

        if (device.Protocol != CollectionProtocol.Modbus &&
            device.Protocol != CollectionProtocol.Mqtt &&
            device.Protocol != CollectionProtocol.OpcUa)
        {
            device.Connection = null;
            device.ConnectionId = null;
            return;
        }

        var hasDriverConfiguration = device.Protocol is CollectionProtocol.Mqtt or CollectionProtocol.OpcUa;
        var configurationJson = hasDriverConfiguration
            ? driverConfigurationJson is null && !string.IsNullOrWhiteSpace(device.Connection?.ConfigurationJson)
                ? device.Connection.ConfigurationJson
                : MergeDriverSecrets(
                    driverConfigurationJson,
                    device.Connection?.ConfigurationJson,
                    device.Protocol == CollectionProtocol.Mqtt)
            : "{}";

        if (device.Protocol == CollectionProtocol.Mqtt)
            ValidateMqttConfiguration(device, configurationJson);
        else if (device.Protocol == CollectionProtocol.OpcUa)
            ValidateOpcUaConfiguration(device, configurationJson);

        var candidate = new Connection
        {
            Name = device.Protocol switch
            {
                CollectionProtocol.Mqtt => $"MQTT - {device.Name}",
                CollectionProtocol.OpcUa => $"OPC UA - {device.Name}",
                _ => $"Modbus {device.ModbusMode} - {device.Name}"
            },
            Protocol = device.Protocol,
            DriverId = device.DriverId,
            IsEnabled = true,
            TimeoutMs = 5000,
            ConfigurationVersion = Math.Max(1,
                (existingDevices.FirstOrDefault(existing => existing.Id == device.Id)?.Connection?.ConfigurationVersion ?? 0) + 1),
            ConfigurationJson = configurationJson,
            ModbusMode = device.ModbusMode,
            Address = device.ModbusMode == ModbusConnectionMode.Rtu
                ? ConnectionAddressNormalizer.NormalizeSerialAddress(device.Address)
                : device.Address.Trim(),
            Port = device.ModbusMode == ModbusConnectionMode.Rtu ? null : device.Port,
            ModbusBaudRate = device.ModbusBaudRate,
            ModbusDataBits = device.ModbusDataBits,
            ModbusParity = device.ModbusParity,
            ModbusStopBits = device.ModbusStopBits,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        if (device.Connection is not null && ConnectionMatches(device.Connection, candidate))
            return;

        if (device.Protocol is CollectionProtocol.Mqtt or CollectionProtocol.OpcUa)
        {
            // Subscription clients are device-scoped; sharing a Connection row would
            // duplicate independent MQTT/OPC UA sessions for the same logical device.
            device.Connection = candidate;
            device.ConnectionId = null;
            return;
        }

        var otherDevices = existingDevices.Where(existing => existing.Id != excludedDeviceId).ToList();

        if (device.ConnectionId.HasValue && device.Connection is null)
        {
            var selectedConnection = existingDevices
                .Where(existing => existing.ConnectionId == device.ConnectionId.Value && existing.Connection is not null)
                .Select(existing => existing.Connection)
                .FirstOrDefault();
            if (selectedConnection is null || !ConnectionMatches(selectedConnection, candidate))
                throw new InvalidOperationException(
                    $"连接 ID={device.ConnectionId.Value} 不存在，或其协议与设备通信参数不匹配。");

            if (device.ModbusMode == ModbusConnectionMode.Rtu)
            {
                var conflict = otherDevices.FirstOrDefault(existing =>
                    existing.Protocol == CollectionProtocol.Modbus &&
                    existing.ModbusMode == ModbusConnectionMode.Rtu &&
                    string.Equals(
                        ConnectionAddressNormalizer.NormalizeSerialAddress(existing.Address),
                        candidate.Address,
                        StringComparison.Ordinal) &&
                    (existing.ModbusBaudRate != candidate.ModbusBaudRate ||
                     existing.ModbusDataBits != candidate.ModbusDataBits ||
                     existing.ModbusParity != candidate.ModbusParity ||
                     existing.ModbusStopBits != candidate.ModbusStopBits));
                if (conflict is not null)
                    throw new InvalidOperationException(
                        $"串口 {candidate.Address} 与设备“{conflict.Name}”的串口参数冲突。");
            }

            device.Connection = selectedConnection;
            return;
        }

        // A changed legacy transport configuration gets a new Connection instead of
        // mutating a connection that other devices may still share.
        device.ConnectionId = null;

        if (device.ModbusMode == ModbusConnectionMode.Rtu)
        {
            var samePortDevices = otherDevices
                .Where(existing => existing.Protocol == CollectionProtocol.Modbus &&
                                   existing.ModbusMode == ModbusConnectionMode.Rtu &&
                                   string.Equals(
                                       ConnectionAddressNormalizer.NormalizeSerialAddress(existing.Address),
                                       candidate.Address,
                                       StringComparison.Ordinal))
                .ToList();

            var conflictingDevice = samePortDevices.FirstOrDefault(existing =>
                existing.ModbusBaudRate != candidate.ModbusBaudRate ||
                existing.ModbusDataBits != candidate.ModbusDataBits ||
                existing.ModbusParity != candidate.ModbusParity ||
                existing.ModbusStopBits != candidate.ModbusStopBits);
            if (conflictingDevice is not null)
                throw new InvalidOperationException(
                    $"串口 {candidate.Address} 已被设备“{conflictingDevice.Name}”使用，串口参数不一致；同一串口必须使用相同波特率、数据位、校验位和停止位。");

            var reusable = samePortDevices.FirstOrDefault(existing => existing.Connection is not null)?.Connection;
            if (reusable is not null)
            {
                device.Connection = reusable;
                return;
            }
        }
        else if (device.Connection is not null && ConnectionMatches(device.Connection, candidate))
        {
            // TCP connections are never merged based only on host and port.
            return;
        }

        device.Connection = candidate;
        device.ConnectionId = null;
    }

    private static bool ConnectionMatches(Connection left, Connection right) =>
        left.Protocol == right.Protocol &&
        string.Equals(left.DriverId, right.DriverId, StringComparison.OrdinalIgnoreCase) &&
        left.ModbusMode == right.ModbusMode &&
        string.Equals(left.Address, right.Address,
            left.ModbusMode == ModbusConnectionMode.Rtu ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase) &&
        left.Port == right.Port &&
        left.ModbusBaudRate == right.ModbusBaudRate &&
        left.ModbusDataBits == right.ModbusDataBits &&
        left.ModbusParity == right.ModbusParity &&
        left.ModbusStopBits == right.ModbusStopBits &&
        string.Equals(left.ConfigurationJson, right.ConfigurationJson, StringComparison.Ordinal);

    private static string MergeDriverSecrets(string? incomingJson, string? existingJson, bool applyMqttDefaults)
    {
        var incoming = ParseConfiguration(incomingJson);
        var existing = ParseConfiguration(existingJson);
        if (applyMqttDefaults)
        {
            incoming["topic"] ??= "edge/telemetry";
            incoming["qos"] ??= 1;
            incoming["useTls"] ??= false;
        }
        foreach (var secretName in new[] { "password", "secret", "token" })
            if (string.IsNullOrWhiteSpace(ReadConfigurationString(incoming, secretName)) &&
                !string.IsNullOrWhiteSpace(ReadConfigurationString(existing, secretName)))
                incoming[secretName] = existing[secretName]!.DeepClone();
        return incoming.ToJsonString();
    }

    private static JsonObject ParseConfiguration(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new JsonObject();
        try { return JsonNode.Parse(json) as JsonObject ?? throw new InvalidOperationException("驱动配置必须为 JSON 对象。"); }
        catch (JsonException ex) { throw new InvalidOperationException("驱动配置不是有效的 JSON。", ex); }
    }

    private static void ValidateMqttConfiguration(Device device, string json)
    {
        if (string.IsNullOrWhiteSpace(device.Address))
            throw new InvalidOperationException("MQTT Broker 地址不能为空。");
        if (device.Port is < 1 or > 65535)
            throw new InvalidOperationException("MQTT Broker 端口必须为 1 到 65535。");
        var endpoint = device.Address.Contains("://", StringComparison.Ordinal) ? device.Address : $"mqtt://{device.Address}";
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "mqtt" && uri.Scheme != "mqtts") ||
            string.IsNullOrWhiteSpace(uri.Host) || uri.AbsolutePath != "/" ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.UserInfo))
            throw new InvalidOperationException("MQTT Broker 地址应为主机名、IP 地址或 mqtt(s)://host 格式。");

        var config = ParseConfiguration(json);
        var topic = ReadConfigurationString(config, "topic");
        var qos = ReadConfigurationInteger(config, "qos") ?? 1;
        var username = ReadConfigurationString(config, "username");
        var password = ReadConfigurationString(config, "password");
        if (string.IsNullOrWhiteSpace(topic) || topic.Contains('\0'))
            throw new InvalidOperationException("MQTT 订阅主题不能为空或包含空字符。");
        if (qos is < 0 or > 2)
            throw new InvalidOperationException("MQTT QoS 必须为 0、1 或 2。");
        if (!string.IsNullOrWhiteSpace(password) && string.IsNullOrWhiteSpace(username))
            throw new InvalidOperationException("填写 MQTT 密码时必须同时填写用户名。");
    }

    private static void ValidateOpcUaConfiguration(Device device, string json)
    {
        if (!Uri.TryCreate(device.Address, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, "opc.tcp", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new InvalidOperationException("OPC UA 端点应为完整的 opc.tcp://主机:端口/路径 地址。");

        var configuration = ParseConfiguration(json);
        var username = ReadConfigurationString(configuration, "username");
        var password = ReadConfigurationString(configuration, "password");
        if (!string.IsNullOrWhiteSpace(password) && string.IsNullOrWhiteSpace(username))
            throw new InvalidOperationException("填写 OPC UA 密码时必须同时填写用户名。");
    }

    private static string? ReadConfigurationString(JsonObject configuration, string key)
    {
        if (configuration[key] is null) return null;
        if (configuration[key] is JsonValue value && value.TryGetValue<string>(out var result)) return result;
        throw new InvalidOperationException($"MQTT 配置项 {key} 必须为字符串。");
    }

    private static int? ReadConfigurationInteger(JsonObject configuration, string key)
    {
        if (configuration[key] is null) return null;
        if (configuration[key] is JsonValue value && value.TryGetValue<int>(out var result)) return result;
        throw new InvalidOperationException($"MQTT 配置项 {key} 必须为整数。");
    }

    /// <summary>启用设备采集</summary>
    public async Task EnableDeviceAsync(int deviceId, CancellationToken cancellationToken = default, IDisposable? mutationOperation = null)
    {
        var ownsMutation = mutationOperation is null;
        using var ownedMutation = ownsMutation ? await _collectionService.BeginDeviceMutationAsync(deviceId, cancellationToken) : null;
        var activeMutation = mutationOperation ?? ownedMutation!;
        var device = await _deviceRepo.GetByIdAsync(deviceId);
        if (device == null)
            throw new InvalidOperationException($"设备 ID={deviceId} 不存在");

        device.IsEnabled = true;
        await _deviceRepo.UpdateAsync(device);
        await _collectionService.StartDeviceTaskByIdAsync(deviceId, cancellationToken, activeMutation);
        _logger.LogInformation("启用设备采集：{DeviceName} (ID={Id})", device.Name, deviceId);
    }

    /// <summary>禁用设备采集</summary>
    public async Task DisableDeviceAsync(int deviceId, CancellationToken cancellationToken = default, IDisposable? mutationOperation = null)
    {
        var ownsMutation = mutationOperation is null;
        using var ownedMutation = ownsMutation ? await _collectionService.BeginDeviceMutationAsync(deviceId, cancellationToken) : null;
        var activeMutation = mutationOperation ?? ownedMutation!;
        var device = await _deviceRepo.GetByIdAsync(deviceId);
        if (device == null)
            throw new InvalidOperationException($"设备 ID={deviceId} 不存在");

        device.IsEnabled = false;
        foreach (var point in device.DataPoints)
        {
            point.IsControllable = false;
            point.ControlPolicyVersion = checked(point.ControlPolicyVersion + 1);
        }
        await _deviceRepo.UpdateAsync(device);
        await _collectionService.StopDeviceAsync(deviceId, cancellationToken, activeMutation);
        _logger.LogInformation("禁用设备采集：{DeviceName} (ID={Id})", device.Name, deviceId);
    }

    /// <summary>删除设备（级联删除数据点和映射关系）</summary>
    public async Task DeleteDeviceAsync(int id, CancellationToken cancellationToken = default, IDisposable? mutationOperation = null)
    {
        var ownsMutation = mutationOperation is null;
        using var ownedMutation = ownsMutation ? await _collectionService.BeginDeviceMutationAsync(id, cancellationToken) : null;
        var activeMutation = mutationOperation ?? ownedMutation!;
        var device = await _deviceRepo.GetFreshByIdAsync(id, cancellationToken)
            ?? throw new GatewayNotFoundException($"Device ID={id} was not found");
        await _collectionService.StopDeviceAsync(id, cancellationToken, activeMutation);
        await _deviceRepo.DeleteAsync(id);
        _logger.LogInformation("删除设备 ID={Id}", id);
    }

    // ==================== 数据点管理 ====================

    /// <summary>获取设备下的所有数据点</summary>
    public Task<IEnumerable<DataPoint>> GetDataPointsAsync(int deviceId) =>
        _dataPointRepo.GetByDeviceIdAsync(deviceId);

    /// <summary>分页查询设备数据点</summary>
    public Task<(List<DataPoint> Items, int Total, int EnabledTotal)> GetPagedDataPointsAsync(int deviceId, int page, int pageSize, string? search = null, int? dataType = null, bool? isEnabled = null) =>
        _dataPointRepo.GetPagedByDeviceIdAsync(deviceId, page, pageSize, search, dataType, isEnabled);

    /// <summary>获取单个数据点</summary>
    public Task<DataPoint?> GetDataPointAsync(int id) =>
        _dataPointRepo.GetByIdAsync(id);

    /// <summary>新增数据点</summary>
    public async Task<DataPoint> CreateDataPointAsync(
        DataPoint dataPoint,
        CancellationToken cancellationToken = default,
        IDisposable? mutationOperation = null)
    {
        var ownsMutation = mutationOperation is null;
        using var ownedMutation = ownsMutation ? await _collectionService.BeginDeviceMutationAsync(dataPoint.DeviceId, cancellationToken) : null;
        var activeMutation = mutationOperation ?? ownedMutation!;
        // 验证同一设备下 Tag 唯一性
        var existingPoints = await _dataPointRepo.GetByDeviceIdAsync(dataPoint.DeviceId);
        if (existingPoints.Any(p => p.Tag == dataPoint.Tag))
        {
            throw new GatewayConflictException($"设备下已存在 Tag 为 '{dataPoint.Tag}' 的数据点");
        }

        dataPoint.ControlPolicyVersion = 0;
        var created = await _dataPointRepo.AddAsync(dataPoint);
        await _collectionService.RefreshDeviceDataPointsAsync(dataPoint.DeviceId, cancellationToken, activeMutation);
        _logger.LogInformation("新增数据点：{Tag} (设备 ID={DeviceId})", created.Tag, created.DeviceId);
        return created;
    }

    /// <summary>批量导入数据点；已存在的 Tag 保留原数据并计为跳过。</summary>
    public async Task<DataPointImportResult> ImportDataPointsAsync(
        Device device,
        IReadOnlyCollection<DataPoint> importedPoints,
        CancellationToken cancellationToken = default,
        IDisposable? mutationOperation = null)
    {
        var ownsMutation = mutationOperation is null;
        using var ownedMutation = ownsMutation ? await _collectionService.BeginDeviceMutationAsync(device.Id, cancellationToken) : null;
        var activeMutation = mutationOperation ?? ownedMutation!;
        var existingTags = (await _dataPointRepo.GetByDeviceIdAsync(device.Id))
            .Select(point => point.Tag)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pointsToCreate = new List<DataPoint>(importedPoints.Count);
        var skipped = 0;

        foreach (var point in importedPoints)
        {
            if (!existingTags.Add(point.Tag))
            {
                skipped++;
                continue;
            }

            point.DeviceId = device.Id;
            // CSV 导入只能建立点位配置，不能继承文件中的控制授权。
            point.IsControllable = false;
            pointsToCreate.Add(point);
        }

        if (pointsToCreate.Count > 0)
        {
            await _dataPointRepo.SaveRangeAsync(pointsToCreate, cancellationToken);
            await _collectionService.RefreshDeviceDataPointsAsync(device.Id, cancellationToken, activeMutation);
        }

        _logger.LogInformation("设备 {DeviceId} 批量导入点位：新增 {Created}，跳过 {Skipped}",
            device.Id, pointsToCreate.Count, skipped);
        return new DataPointImportResult(pointsToCreate.Count, skipped);
    }

    /// <summary>更新数据点</summary>
    public async Task UpdateDataPointAsync(
        DataPoint dataPoint,
        CancellationToken cancellationToken = default,
        IDisposable? mutationOperation = null)
    {
        var ownsMutation = mutationOperation is null;
        using var ownedMutation = ownsMutation ? await _collectionService.BeginDeviceMutationAsync(dataPoint.DeviceId, cancellationToken) : null;
        var activeMutation = mutationOperation ?? ownedMutation!;
        // 验证同一设备下 Tag 唯一性（排除当前数据点）
        var existingPoints = await _dataPointRepo.GetByDeviceIdAsync(dataPoint.DeviceId);
        if (existingPoints.Any(p => p.Tag == dataPoint.Tag && p.Id != dataPoint.Id))
        {
            throw new InvalidOperationException($"设备下已存在 Tag 为 '{dataPoint.Tag}' 的数据点");
        }

        var persistedPoint = await _dataPointRepo.GetFreshByIdAsync(dataPoint.Id, cancellationToken);
        if (persistedPoint is not null)
        {
            if (persistedPoint.DeviceId != dataPoint.DeviceId)
                throw new GatewayConflictException("数据点不能通过更新请求迁移到其他设备；请在目标设备重新创建点位。" );

            var targetChanged = ControlTargetChanged(persistedPoint, dataPoint);
            var permissionChanged = persistedPoint.IsControllable != dataPoint.IsControllable;
            // 策略版本由服务端递增，忽略请求 DTO 中的版本值。
            dataPoint.ControlPolicyVersion = persistedPoint.ControlPolicyVersion;
            if (targetChanged)
            {
                // 同一次 DTO 更新不能既替换目标又重新授权，必须保存目标后再单独开启允许控制。
                dataPoint.IsControllable = false;
            }

            if (targetChanged || permissionChanged)
            {
                // 管理 API 的唯一授权开关同时承担目标版本保护，客户端不能指定版本绕过并发检查。
                dataPoint.ControlPolicyVersion = checked(persistedPoint.ControlPolicyVersion + 1);
            }
        }

        await _dataPointRepo.UpdateAsync(dataPoint);
        await _collectionService.RefreshDeviceDataPointsAsync(dataPoint.DeviceId, cancellationToken, activeMutation);
        _logger.LogInformation("更新数据点：{Tag} (ID={Id})", dataPoint.Tag, dataPoint.Id);
    }

    /// <summary>判断控制目标或工程边界是否变化，供控制执行中的配置快照识别更新。</summary>
    private static bool ControlTargetChanged(DataPoint previous, DataPoint updated) =>
        previous.DeviceId != updated.DeviceId ||
        !string.Equals(previous.Tag, updated.Tag, StringComparison.Ordinal) ||
        !string.Equals(previous.Address, updated.Address, StringComparison.Ordinal) ||
        previous.DataType != updated.DataType || previous.RegisterLength != updated.RegisterLength ||
        previous.ModbusSlaveId != updated.ModbusSlaveId || previous.ModbusByteOrder != updated.ModbusByteOrder ||
        previous.Scale != updated.Scale || previous.Offset != updated.Offset ||
        !string.Equals(previous.Unit, updated.Unit, StringComparison.Ordinal) ||
        previous.IsEnabled != updated.IsEnabled ||
        !string.Equals(previous.ControlMin, updated.ControlMin, StringComparison.Ordinal) ||
        !string.Equals(previous.ControlMax, updated.ControlMax, StringComparison.Ordinal) ||
        !string.Equals(previous.ControlTolerance, updated.ControlTolerance, StringComparison.Ordinal);

    /// <summary>删除数据点</summary>
    public async Task DeleteDataPointAsync(
        int deviceId,
        int dataPointId,
        CancellationToken cancellationToken = default,
        IDisposable? mutationOperation = null)
    {
        var ownsMutation = mutationOperation is null;
        using var ownedMutation = ownsMutation ? await _collectionService.BeginDeviceMutationAsync(deviceId, cancellationToken) : null;
        var activeMutation = mutationOperation ?? ownedMutation!;
        var point = await _dataPointRepo.GetFreshByIdAsync(dataPointId, cancellationToken);
        if (point is null || point.DeviceId != deviceId)
            throw new GatewayNotFoundException($"Data point ID={dataPointId} was not found for device ID={deviceId}");

        await _dataPointRepo.DeleteAsync(dataPointId);
        await _collectionService.RefreshDeviceDataPointsAsync(deviceId, cancellationToken, activeMutation);
        _logger.LogInformation("删除设备 {DeviceId} 下的数据点 ID={Id}", deviceId, dataPointId);
    }

    // ==================== 通道映射管理 ====================

    /// <summary>
    /// 将数据点绑定到发送通道（建立映射关系）
    /// 采集的数据将通过该通道发送出去
    /// </summary>
    /// <param name="channelId">目标发送通道 ID</param>
    /// <param name="dataPointIds">要绑定的数据点 ID 列表</param>
    public async Task<ChannelMutationResult?> BindDataPointsToChannelAsync(int channelId, IEnumerable<int> dataPointIds)
    {
        using var mutationLock = await ChannelMutationLocks.LockAsync(channelId);
        var channel = await _channelRepo.GetByIdAsync(channelId)
            ?? throw new InvalidOperationException($"通道 ID={channelId} 不存在");

        var existingMappings = (await _mappingRepo.GetByChannelIdAsync(channelId))
            .Select(m => m.DataPointId)
            .ToHashSet();

        // 仅添加尚未绑定的数据点（避免重复）
        var newMappings = dataPointIds.Distinct()
            .Where(id => !existingMappings.Contains(id))
            .Select(id => new ChannelDataPointMapping
            {
                ChannelId   = channelId,
                DataPointId = id,
                IsEnabled   = true
            })
            .ToList();

        if (newMappings.Count == 0)
            return null;

        var oldFingerprint = ComputeChannelStateFingerprint(channel);
        var newFingerprint = ChannelConfigurationVersion.ComputeState(
            channel, channel.DataPointMappings.Concat(newMappings));
        if (channel.IsEnabled)
            await _sendService.DisableChannelAsync(channelId);

        var operation = NewChannelOperation(channelId, "MappingUpdate", oldFingerprint, newFingerprint);
        try
        {
            await _mappingRepo.AddRangeWithOperationAsync(newMappings, operation);
        }
        catch
        {
            if (channel.IsEnabled)
                await RestoreCommittedChannelRuntimeAsync(channelId);
            throw;
        }

        var result = await ApplyChannelOperationAsync(operation, CancellationToken.None, channelMutationLockHeld: true);
        _logger.LogInformation("通道 [{ChannelName}] 已保存 {Count} 条点位映射", channel.Name, newMappings.Count);
        return result;
    }

    /// <summary>获取所有发送通道</summary>
    public Task<IEnumerable<Channel>> GetAllChannelsAsync() =>
        _channelRepo.GetAllAsync();

    /// <summary>新增发送通道</summary>
    public async Task<Channel> CreateChannelAsync(Channel channel)
    {
        var created = await _channelRepo.AddAsync(channel);
        _logger.LogInformation("新增发送通道：{ChannelName}", created.Name);
        return created;
    }

    /// <summary>获取通道的所有数据点映射关系（含导航属性）</summary>
    public Task<IEnumerable<ChannelDataPointMapping>> GetChannelMappingsAsync(int channelId) =>
        _mappingRepo.GetByChannelIdAsync(channelId);

    /// <summary>分页查询通道映射</summary>
    public Task<(List<ChannelDataPointMapping> Items, int Total)> GetPagedChannelMappingsAsync(int channelId, int page, int pageSize, string? search = null, bool? isEnabled = null) =>
        _mappingRepo.GetPagedByChannelIdAsync(channelId, page, pageSize, search, isEnabled);

    /// <summary>删除映射关系</summary>
    public async Task<ChannelMutationResult?> DeleteMappingAsync(int mappingId)
    {
        var mapping = await _mappingRepo.GetByIdAsync(mappingId);
        if (mapping is null)
            return null;

        var channelId = mapping.ChannelId;
        using var mutationLock = await ChannelMutationLocks.LockAsync(channelId);
        mapping = await _mappingRepo.GetByIdAsync(mappingId);
        if (mapping is null)
            return null;
        var channel = await _channelRepo.GetByIdAsync(channelId);
        var channelEnabled = channel?.IsEnabled == true;
        var oldFingerprint = channel is null ? null : ComputeChannelStateFingerprint(channel);
        var newFingerprint = channel is null
            ? null
            : ChannelConfigurationVersion.ComputeState(channel, channel.DataPointMappings.Where(item => item.Id != mappingId));
        if (channelEnabled)
            await _sendService.DisableChannelAsync(channelId);

        var operation = NewChannelOperation(channelId, "MappingUpdate", oldFingerprint, newFingerprint);
        try
        {
            await _mappingRepo.DeleteWithOperationAsync(mappingId, operation);
        }
        catch
        {
            if (channelEnabled)
                await RestoreCommittedChannelRuntimeAsync(channelId);
            throw;
        }

        var result = await ApplyChannelOperationAsync(operation, CancellationToken.None, channelMutationLockHeld: true);
        _logger.LogInformation("已保存通道映射删除：MappingId={MappingId}, OperationId={OperationId}", mappingId, operation.OperationId);
        return result;
    }

    /// <summary>启用发送通道</summary>
    public async Task<ChannelMutationResult> EnableChannelAsync(int channelId)
    {
        using var mutationLock = await ChannelMutationLocks.LockAsync(channelId);
        var channel = await _channelRepo.GetByIdAsync(channelId);
        if (channel == null)
            throw new InvalidOperationException($"通道 ID={channelId} 不存在");

        var oldFingerprint = ComputeChannelStateFingerprint(channel);
        channel.IsEnabled = true;
        var operation = await _channelRepo.UpdateWithOperationAsync(channel, "Enable", oldFingerprint,
            ComputeChannelStateFingerprint(channel));
        var result = await ApplyChannelOperationAsync(operation, CancellationToken.None, channelMutationLockHeld: true);
        
        // 动态启用发送服务
        // 运行时应用状态通过结果返回给管理接口。
        
        _logger.LogInformation("启用发送通道：{ChannelName} (ID={Id})", channel.Name, channelId);
        return result;
    }

    /// <summary>停用发送通道</summary>
    public async Task<ChannelMutationResult> DisableChannelAsync(int channelId)
    {
        using var mutationLock = await ChannelMutationLocks.LockAsync(channelId);
        var channel = await _channelRepo.GetByIdAsync(channelId);
        if (channel == null)
            throw new InvalidOperationException($"通道 ID={channelId} 不存在");

        var wasEnabled = channel.IsEnabled;
        var oldFingerprint = ComputeChannelStateFingerprint(channel);
        if (wasEnabled)
            await _sendService.DisableChannelAsync(channelId);
        channel.IsEnabled = false;
        ChannelConfigurationOperation operation;
        try
        {
            operation = await _channelRepo.UpdateWithOperationAsync(channel, "Disable", oldFingerprint,
                ComputeChannelStateFingerprint(channel));
        }
        catch
        {
            if (wasEnabled)
                await RestoreCommittedChannelRuntimeAsync(channelId);
            throw;
        }
        var result = await ApplyChannelOperationAsync(operation, CancellationToken.None, channelMutationLockHeld: true);

        _logger.LogInformation("停用发送通道：{ChannelName} (ID={Id})", channel.Name, channelId);
        return result;
    }

    /// <summary>更新发送通道</summary>
    public async Task<ChannelMutationResult> UpdateChannelAsync(Channel channel, string? expectedFingerprint = null)
    {
        using var mutationLock = await ChannelMutationLocks.LockAsync(channel.Id);
        var persisted = await _channelRepo.GetByIdNoTrackingAsync(channel.Id)
            ?? throw new InvalidOperationException($"通道 ID={channel.Id} 不存在");
        var oldFingerprint = ComputeChannelStateFingerprint(persisted);
        if (expectedFingerprint is not null &&
            !string.Equals(expectedFingerprint, oldFingerprint, StringComparison.Ordinal))
            throw new GatewayConflictException("通道配置已被其他请求修改，请刷新后再提交。", null);
        var newFingerprint = ComputeChannelStateFingerprint(channel);
        if (persisted.IsEnabled)
            await _sendService.DisableChannelAsync(channel.Id);

        ChannelConfigurationOperation operation;
        try
        {
            operation = await _channelRepo.UpdateWithOperationAsync(channel, "Update", oldFingerprint, newFingerprint);
        }
        catch
        {
            if (persisted.IsEnabled)
                await RestoreCommittedChannelRuntimeAsync(channel.Id);
            throw;
        }
        var result = await ApplyChannelOperationAsync(operation, CancellationToken.None, channelMutationLockHeld: true);
        _logger.LogInformation("更新发送通道：{ChannelName} (ID={Id})", channel.Name, channel.Id);
        return result;
    }

    /// <summary>删除发送通道（级联删除映射关系）</summary>
    public async Task<ChannelMutationResult> DeleteChannelAsync(int channelId)
    {
        using var mutationLock = await ChannelMutationLocks.LockAsync(channelId);
        var channel = await _channelRepo.GetByIdNoTrackingAsync(channelId)
            ?? throw new InvalidOperationException($"通道 ID={channelId} 不存在");
        await _sendService.DisableChannelAsync(channelId);
        ChannelConfigurationOperation operation;
        try
        {
            operation = await _channelRepo.DeleteWithOperationAsync(channelId, ComputeChannelStateFingerprint(channel));
        }
        catch
        {
            if (channel.IsEnabled)
                await RestoreCommittedChannelRuntimeAsync(channelId);
            throw;
        }
        var result = await ApplyChannelOperationAsync(operation, CancellationToken.None, channelMutationLockHeld: true);

        _logger.LogInformation("已删除发送通道配置：ChannelId={Id}, OperationId={OperationId}", channelId, operation.OperationId);
        return result;
    }

    /// <summary>启动发送工作器前完成上次进程留下的通道变更和可靠队列清理。</summary>
    public async Task RecoverPendingChannelOperationsAsync(CancellationToken cancellationToken = default)
    {
        var operations = await _channelRepo.GetPendingOperationsAsync(cancellationToken);
        foreach (var operation in operations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ApplyChannelOperationAsync(operation, cancellationToken);
        }
    }

    /// <summary>按操作号读取已提交通道变更的运行时进度。</summary>
    public async Task<ChannelOperationStatus?> GetChannelOperationStatusAsync(
        string operationId, CancellationToken cancellationToken = default)
    {
        var operation = await _channelRepo.GetOperationByIdAsync(operationId, cancellationToken);
        return operation is null ? null : ToChannelOperationStatus(operation);
    }

    /// <summary>读取各通道最新操作，供卡片页刷新后恢复持久化进度和当前 Worker 状态。</summary>
    public async Task<IReadOnlyList<ChannelOperationStatus>> GetLatestChannelOperationStatusesAsync(
        CancellationToken cancellationToken = default)
    {
        var operations = await _channelRepo.GetLatestOperationsAsync(cancellationToken);
        return operations.Select(ToChannelOperationStatus).ToArray();
    }

    /// <summary>读取单个通道最新操作，供点位映射页刷新后恢复待处理状态。</summary>
    public async Task<ChannelOperationStatus?> GetLatestChannelOperationStatusAsync(
        int channelId, CancellationToken cancellationToken = default)
    {
        var operation = await _channelRepo.GetLatestOperationForChannelAsync(channelId, cancellationToken);
        return operation is null ? null : ToChannelOperationStatus(operation);
    }

    /// <summary>在重新核对目标代际后人工重试需要关注的通道变更。</summary>
    public async Task<ChannelMutationResult> RetryChannelOperationAsync(
        string operationId, CancellationToken cancellationToken = default)
    {
        var requested = await _channelRepo.GetOperationByIdAsync(operationId, cancellationToken)
            ?? throw new GatewayNotFoundException($"Channel operation {operationId} was not found");
        using var mutationLock = await ChannelMutationLocks.LockAsync(requested.ChannelId, cancellationToken);
        var operation = await _channelRepo.GetOperationByIdAsync(operationId, cancellationToken)
            ?? throw new GatewayNotFoundException($"Channel operation {operationId} was not found");
        if (operation.Status != ChannelConfigurationOperation.NeedsAttentionStatus)
            throw new GatewayConflictException("只有需要人工处理的通道操作可以手动重试。", null);

        var latestRevision = await _channelRepo.GetLatestOperationRevisionAsync(operation.ChannelId, cancellationToken);
        if (latestRevision != operation.TargetRevision)
            throw new GatewayConflictException("该通道操作已被更新的配置代际覆盖，不能重试。", null);

        if (operation.OperationType == "Delete")
        {
            if (await _channelRepo.GetByIdNoTrackingAsync(operation.ChannelId) is not null)
                throw new GatewayConflictException("通道删除目标已重新出现，不能对当前通道清理旧代际队列。", null);
        }
        else
        {
            var current = await _channelRepo.GetByIdNoTrackingAsync(operation.ChannelId)
                ?? throw new GatewayConflictException("通道目标已不存在，不能重试旧配置操作。", null);
            if (!string.Equals(ComputeChannelStateFingerprint(current), operation.NewFingerprint, StringComparison.Ordinal))
                throw new GatewayConflictException("通道配置已变化，请先重新保存当前配置后再重试。", null);
        }

        if (!await _channelRepo.TryScheduleManualRetryAsync(operation.OperationId, operation.TargetRevision, cancellationToken))
            throw new GatewayConflictException("通道操作状态已变化，请刷新后再试。", null);

        var pending = await _channelRepo.GetOperationByIdAsync(operationId, cancellationToken)
            ?? throw new InvalidOperationException("已安排的通道操作记录无法重新读取。" );
        return await ApplyChannelOperationCoreAsync(pending, cancellationToken);
    }

    private async Task<ChannelMutationResult> ApplyChannelOperationAsync(
        ChannelConfigurationOperation operation, CancellationToken cancellationToken, bool channelMutationLockHeld = false)
    {
        if (channelMutationLockHeld)
            return await ApplyChannelOperationCoreAsync(operation, cancellationToken);
        using var mutationLock = await ChannelMutationLocks.LockAsync(operation.ChannelId, cancellationToken);
        return await ApplyChannelOperationCoreAsync(operation, cancellationToken);
    }

    private async Task<ChannelMutationResult> ApplyChannelOperationCoreAsync(
        ChannelConfigurationOperation operation, CancellationToken cancellationToken)
    {
        try
        {
            var currentOperation = await _channelRepo.GetOperationByIdAsync(operation.OperationId, cancellationToken);
            if (currentOperation is null)
                return new ChannelMutationResult(operation.OperationId, false,
                    ChannelConfigurationOperation.NeedsAttentionStatus, "通道变更记录已不存在。", operation.TargetRevision, operation.ChannelId);
            if (currentOperation.Status is ChannelConfigurationOperation.AppliedStatus or
                ChannelConfigurationOperation.SupersededStatus or ChannelConfigurationOperation.NeedsAttentionStatus)
                return ToMutationResult(currentOperation);
            if (currentOperation.Status == ChannelConfigurationOperation.RetryWaitingStatus &&
                currentOperation.NextAttemptAtUtc > DateTime.UtcNow)
                return ToMutationResult(currentOperation);

            var latestRevision = await _channelRepo.GetLatestOperationRevisionAsync(currentOperation.ChannelId, cancellationToken);
            if (latestRevision != currentOperation.TargetRevision)
                return await TransitionAndReadResultAsync(currentOperation,
                    ChannelConfigurationOperation.SupersededStatus, "已有更新的通道变更代际。", null, DateTime.UtcNow, cancellationToken);

            if (currentOperation.OperationType == "Delete")
            {
                var recreated = await _channelRepo.GetByIdNoTrackingAsync(currentOperation.ChannelId);
                if (recreated is not null)
                    return await TransitionAndReadResultAsync(currentOperation,
                        ChannelConfigurationOperation.NeedsAttentionStatus,
                        "删除墓碑对应的通道 ID 已重新出现；为保护新代际，队列未清理。", null, DateTime.UtcNow, cancellationToken);

                if (!_sendService.IsChannelRuntimeReleased(currentOperation.ChannelId))
                    await _sendService.DisableChannelAsync(currentOperation.ChannelId);
                if (!_sendService.IsChannelRuntimeReleased(currentOperation.ChannelId))
                    throw new InvalidOperationException("通道运行时资源尚未释放，不能终结可靠队列。");

                // 删除提交后先释放入口和运行资源，再按持久墓碑幂等清理旧代际消息。
                await _sendService.ExpireReliableQueueForChannelAsync(currentOperation.ChannelId, cancellationToken);
            }
            else
            {
                var persisted = await _channelRepo.GetByIdNoTrackingAsync(currentOperation.ChannelId);
                if (persisted is null)
                    return await TransitionAndReadResultAsync(currentOperation,
                        ChannelConfigurationOperation.NeedsAttentionStatus,
                        "待应用通道配置缺失，必须人工核对数据库状态。", null, DateTime.UtcNow, cancellationToken);

                if (currentOperation.NewFingerprint is not null &&
                    !string.Equals(ComputeChannelStateFingerprint(persisted), currentOperation.NewFingerprint, StringComparison.Ordinal))
                    return await TransitionAndReadResultAsync(currentOperation,
                        ChannelConfigurationOperation.SupersededStatus,
                        "持久配置已与操作目标不同；运行时不会应用旧配置。", null, DateTime.UtcNow, cancellationToken);

                if (persisted.IsEnabled)
                {
                    var targetVersion = ChannelConfigurationVersion.Compute(persisted);
                    if (!_sendService.IsChannelRuntimeApplied(currentOperation.ChannelId, targetVersion))
                    {
                        await _sendService.DisableChannelAsync(currentOperation.ChannelId);
                        await _sendService.EnableChannelAsync(currentOperation.ChannelId, cancellationToken);
                    }

                    if (!_sendService.IsChannelRuntimeApplied(currentOperation.ChannelId, targetVersion))
                        throw new InvalidOperationException("目标配置已保存，但对应的通道 Worker 尚未健康接管目标代际。");
                }
                else
                {
                    if (!_sendService.IsChannelRuntimeReleased(currentOperation.ChannelId))
                        await _sendService.DisableChannelAsync(currentOperation.ChannelId);
                    if (!_sendService.IsChannelRuntimeReleased(currentOperation.ChannelId))
                        throw new InvalidOperationException("停用配置已保存，但通道资源仍未释放。");
                }
            }

            return await TransitionAndReadResultAsync(currentOperation,
                ChannelConfigurationOperation.AppliedStatus, null, null, DateTime.UtcNow, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 配置意图继续保留待恢复；不把宿主关停或调用方取消伪装成永久失败。
            throw;
        }
        catch (Exception exception)
        {
            var safeMessage = SanitizeChannelFailure(exception.Message);
            var current = await _channelRepo.GetOperationByIdAsync(operation.OperationId, CancellationToken.None);
            if (current is null)
                return new ChannelMutationResult(operation.OperationId, false,
                    ChannelConfigurationOperation.NeedsAttentionStatus, safeMessage, operation.TargetRevision);

            if (current.Status is ChannelConfigurationOperation.AppliedStatus or
                ChannelConfigurationOperation.SupersededStatus or ChannelConfigurationOperation.NeedsAttentionStatus)
                return ToMutationResult(current);

            var failureStreak = current.FailureStreak + 1;
            var needsAttention = failureStreak >= MaximumAutomaticChannelAttempts;
            var status = needsAttention
                ? ChannelConfigurationOperation.NeedsAttentionStatus
                : ChannelConfigurationOperation.RetryWaitingStatus;
            DateTime? retryAt = needsAttention ? null : ComputeChannelRetryTime(failureStreak);
            try
            {
                await _channelRepo.TryTransitionOperationAsync(
                    current.OperationId, current.TargetRevision, current.Status,
                    status, safeMessage, retryAt, needsAttention ? DateTime.UtcNow : null,
                    CancellationToken.None);
            }
            catch (Exception auditException)
            {
                _logger.LogError(auditException,
                    "通道失败状态无法写回；启动恢复仍会扫描未完成记录：OperationId={OperationId}", operation.OperationId);
            }
            _logger.LogError(exception,
                "通道配置已持久化但运行时或队列应用待恢复：OperationId={OperationId}, ChannelId={ChannelId}",
                operation.OperationId, operation.ChannelId);
            var latest = await _channelRepo.GetOperationByIdAsync(operation.OperationId, CancellationToken.None);
            return latest is null
                ? new ChannelMutationResult(operation.OperationId, false, status, safeMessage, operation.TargetRevision, operation.ChannelId)
                : ToMutationResult(latest);
        }
    }

    private async Task<ChannelMutationResult> TransitionAndReadResultAsync(
        ChannelConfigurationOperation operation,
        string status,
        string? message,
        DateTime? nextAttemptAtUtc,
        DateTime? completedAtUtc,
        CancellationToken cancellationToken)
    {
        await _channelRepo.TryTransitionOperationAsync(
            operation.OperationId, operation.TargetRevision, operation.Status,
            status, message, nextAttemptAtUtc, completedAtUtc, cancellationToken);
        var latest = await _channelRepo.GetOperationByIdAsync(operation.OperationId, cancellationToken);
        return latest is null
            ? new ChannelMutationResult(operation.OperationId, status == ChannelConfigurationOperation.AppliedStatus,
                status, message, operation.TargetRevision, operation.ChannelId)
            : ToMutationResult(latest);
    }

    private ChannelMutationResult ToMutationResult(ChannelConfigurationOperation operation)
    {
        var runtime = _sendService.GetChannelRuntimeStatus(operation.ChannelId);
        return new ChannelMutationResult(operation.OperationId,
            operation.Status == ChannelConfigurationOperation.AppliedStatus,
            operation.Status, operation.LastFailure, operation.TargetRevision, operation.ChannelId,
            runtime.WorkerState, runtime.TransportState, runtime.IngressReady,
            runtime.Generation, runtime.ResourcesReleased);
    }

    private ChannelOperationStatus ToChannelOperationStatus(ChannelConfigurationOperation operation)
    {
        var runtime = _sendService.GetChannelRuntimeStatus(operation.ChannelId);
        return new ChannelOperationStatus(operation.OperationId, operation.ChannelId,
            operation.TargetRevision, operation.OperationType, operation.Status, operation.Attempts,
            operation.LastFailure, operation.CreatedAt, operation.UpdatedAt,
            operation.NextAttemptAtUtc, operation.CompletedAtUtc, runtime.WorkerState,
            runtime.TransportState, runtime.IngressReady, runtime.Generation, runtime.ResourcesReleased);
    }

    private static DateTime ComputeChannelRetryTime(int failureStreak)
    {
        var exponentialSeconds = Math.Min(300, Math.Pow(2, Math.Clamp(failureStreak - 1, 0, 8)));
        var jitterMilliseconds = Random.Shared.Next(0, 1000);
        return DateTime.UtcNow.AddSeconds(exponentialSeconds).AddMilliseconds(jitterMilliseconds);
    }

    private async Task RestoreCommittedChannelRuntimeAsync(int channelId)
    {
        try
        {
            var persisted = await _channelRepo.GetByIdNoTrackingAsync(channelId);
            if (persisted?.IsEnabled == true)
                await _sendService.EnableChannelAsync(channelId);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception,
                "通道配置事务失败后无法立即恢复旧运行时，重启时将按持久配置恢复：ChannelId={ChannelId}", channelId);
        }
    }

    private static ChannelConfigurationOperation NewChannelOperation(
        int channelId, string operationType, string? oldFingerprint, string? newFingerprint) => new()
    {
        OperationId = Guid.NewGuid().ToString("N"),
        ChannelId = channelId,
        OperationType = operationType,
        OldFingerprint = oldFingerprint,
        NewFingerprint = newFingerprint,
        Status = ChannelConfigurationOperation.PendingApplyStatus,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow
    };

    private static string ComputeChannelStateFingerprint(Channel channel)
        => ChannelConfigurationVersion.ComputeState(channel);

    private static string SanitizeChannelFailure(string message)
    {
        var safeMessage = System.Text.RegularExpressions.Regex.Replace(message,
            "(?i)(password|token|authorization|secret)(\\s*[:=]\\s*)(?:bearer\\s+)?[^&\\s,;]+",
            "$1$2[redacted]");
        return safeMessage.Length <= 500 ? safeMessage : safeMessage[..500];
    }

    /// <summary>启动设备采集</summary>
    public async Task StartDeviceCollectionAsync(int deviceId, CancellationToken cancellationToken = default)
    {
        await _collectionService.StartDeviceTaskByIdAsync(deviceId, cancellationToken);
    }

    /// <summary>停止设备采集</summary>
    public Task StopDeviceCollectionAsync(int deviceId, CancellationToken cancellationToken = default)
    {
        return _collectionService.StopDeviceAsync(deviceId, cancellationToken);
    }
}
/// <summary>
/// 承载设备配置、运行状态与生命周期操作的结果及状态，使调用方能够区分成功、拒绝和可恢复失败。
/// </summary>

public sealed record DataPointImportResult(int Created, int Skipped);
