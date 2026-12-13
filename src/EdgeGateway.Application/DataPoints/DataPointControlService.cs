// 业务说明：本应用模块编排点位配置、实时值、诊断与控制的业务流程，集中执行规则校验并通过抽象接口调用运行能力。
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Exceptions;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Modbus;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace EdgeGateway.Application.DataPoints;

/// <summary>
/// 点位控制服务。
/// 负责校验设备与点位状态，调用对应协议策略执行写入，并刷新实时快照。
/// </summary>
public class DataPointControlService
{
    private readonly IDataPointRepository _dataPointRepository;
    private readonly IDeviceRepository _deviceRepository;
    private readonly ICollectionStrategyRegistry _strategyRegistry;
    private readonly IDataCollectionRuntime _collectionService;
    private readonly IControlCommandAuditStore _controlCommandAuditStore;
    private readonly ILogger<DataPointControlService> _logger;

    public DataPointControlService(
        IDataPointRepository dataPointRepository,
        IDeviceRepository deviceRepository,
        ICollectionStrategyRegistry strategyRegistry,
        IDataCollectionRuntime collectionService,
        IControlCommandAuditStore controlCommandAuditStore,
        ILogger<DataPointControlService> logger)
    {
        _dataPointRepository = dataPointRepository;
        _deviceRepository = deviceRepository;
        _strategyRegistry = strategyRegistry;
        _collectionService = collectionService;
        _controlCommandAuditStore = controlCommandAuditStore;
        _logger = logger;
    }

    /// <summary>
    /// 检查设备和点位控制条件后，将目标值写入设备并返回实际结果。
    /// </summary>
    public async Task<object?> ControlAsync(
        int deviceId,
        int dataPointId,
        object? value,
        CancellationToken cancellationToken = default,
        string? actor = null,
        string? commandId = null,
        string? requestedTag = null,
        ControlValueMode valueMode = ControlValueMode.Raw,
        DateTimeOffset? expiresAt = null)
    {
        commandId = NormalizeCommandId(commandId);
        actor = NormalizeActor(actor);
        var requestFingerprint = ComputeRequestFingerprint(deviceId, dataPointId, requestedTag, value, actor, valueMode, expiresAt);
        var (created, audit) = await _controlCommandAuditStore.BeginAsync(new ControlCommandAudit
        {
            CommandId = commandId,
            DeviceId = deviceId,
            DataPointId = dataPointId,
            Tag = requestedTag ?? $"point:{dataPointId}",
            Actor = actor,
            RequestFingerprint = requestFingerprint,
            Status = "Writing"
        }, cancellationToken);

        if (!created)
        {
            var legacyFingerprint = valueMode == ControlValueMode.Raw && expiresAt is null
                ? ComputeLegacyRequestFingerprint(deviceId, dataPointId, requestedTag, value, actor)
                : null;
            if (!string.Equals(audit.RequestFingerprint, requestFingerprint, StringComparison.Ordinal) &&
                !string.Equals(audit.RequestFingerprint, legacyFingerprint, StringComparison.Ordinal))
                throw new GatewayConflictException("CommandId 已用于不同的调用者、点位或控制值。");
            return ReplayExistingCommand(audit);
        }

        try
        {
            // 同一绝对截止时间同时约束许可排队、连接和写入；重复命令在上方直接重放历史结果。
            var now = DateTimeOffset.UtcNow;
            var deadline = now.AddSeconds(30);
            if (expiresAt is { } requestedDeadline && requestedDeadline < deadline)
                deadline = requestedDeadline;
            if (deadline <= now)
                throw new InvalidOperationException("控制命令已超过有效截止时间，设备未收到写入。");
            using var commandDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            commandDeadline.CancelAfter(deadline - now);
            cancellationToken = commandDeadline.Token;

            var actualValue = await ExecuteControlAsync(
                deviceId, dataPointId, value, commandId, cancellationToken, actor, requestedTag, valueMode, deadline);
            try
            {
                await _controlCommandAuditStore.UpdateAsync(
                    commandId, "Confirmed", requestedTag ?? audit.Tag, null, null,
                    JsonSerializer.Serialize(actualValue), null, null, cancellationToken);
            }
            catch (Exception exception)
            {
                throw new UnknownControlOutcomeException(
                    "设备回读已匹配，但审计库未能确认命令结果；请先读取设备当前值，再决定是否重新提交。", exception);
            }
            return actualValue;
        }
        catch (UnknownControlOutcomeException exception)
        {
            _ = await TryUpdateAuditAsync(commandId, "Unknown", requestedTag ?? audit.Tag, null, null,
                null, "CONTROL_OUTCOME_UNKNOWN", exception.Message);
            throw;
        }
        catch (ControlValueMismatchException exception)
        {
            var mismatchEvidence = JsonSerializer.Serialize(new
            {
                targetRawValue = exception.TargetRawValue,
                actualRawValue = exception.ActualRawValue,
                actualEngineeringValue = exception.ActualEngineeringValue,
                unit = exception.Unit,
                readBackAt = exception.ReadBackAt
            });
            if (!await TryUpdateAuditAsync(commandId, "Mismatch", requestedTag ?? audit.Tag, null, null,
                    mismatchEvidence, "CONTROL_VALUE_MISMATCH", exception.Message))
                throw new UnknownControlOutcomeException("设备回读与目标不一致，但审计库未能保存真实回读证据；请先读取设备当前状态再人工核对。", exception);
            throw;
        }
        catch (Exception exception)
        {
            _ = await TryUpdateAuditAsync(commandId, "Rejected", requestedTag ?? audit.Tag, null, null,
                null, "CONTROL_REJECTED", exception.Message);
            throw;
        }
    }

    private async Task<object?> ExecuteControlAsync(
        int deviceId,
        int dataPointId,
        object? value,
        string commandId,
        CancellationToken cancellationToken,
        string actor,
        string? requestedTag,
        ControlValueMode valueMode,
        DateTimeOffset deadline)
    {
        using var controlOperation = await _collectionService.AcquireControlOperationAsync(deviceId, cancellationToken);
        var dataPoint = await _dataPointRepository.GetFreshByIdAsync(dataPointId, cancellationToken)
            ?? throw new GatewayNotFoundException($"Data point ID={dataPointId} was not found");

        if (requestedTag is not null && !string.Equals(requestedTag, dataPoint.Tag, StringComparison.Ordinal))
            throw new GatewayConflictException("点位编码在控制许可排队期间发生变化，请刷新点位后重新提交。");

        if (dataPoint.DeviceId != deviceId)
            throw new GatewayNotFoundException($"Data point ID={dataPointId} does not belong to device ID={deviceId}");

        if (!dataPoint.IsEnabled)
            throw new InvalidOperationException("The target data point is disabled");

        if (!dataPoint.IsControllable)
            throw new InvalidOperationException("The target data point is not controllable");

        var normalizedValue = ControlValueNormalizer.Normalize(dataPoint, value, valueMode);
        _ = ControlPolicyValidator.ValidateTarget(dataPoint, normalizedValue);

        var device = await _deviceRepository.GetFreshByIdAsync(deviceId, cancellationToken)
            ?? throw new GatewayNotFoundException($"Device ID={deviceId} was not found");

        if (!device.IsEnabled)
            throw new InvalidOperationException("The target device is disabled");

        if (device.Protocol == CollectionProtocol.Modbus && dataPoint.DataType == DataValueType.String)
            throw new InvalidOperationException("Modbus 字符串点位当前不支持写入。");

        // 必须在连接和设备通信开始前复制目标配置；仓储可能返回可变跟踪实体，不能用原对象比较热更新后的值。
        var targetSnapshot = ControlTargetSnapshot.From(device, dataPoint);
        var targetFingerprint = ComputeControlTargetFingerprint(targetSnapshot);
        var targetValueJson = JsonSerializer.Serialize(normalizedValue);
        await _controlCommandAuditStore.UpdateAsync(
            commandId, "Writing", dataPoint.Tag, targetFingerprint, targetValueJson,
            null, null, null, cancellationToken);
        var strategy = _strategyRegistry.Resolve(device);
        object? actualValue = null;
        var writeStarted = false;
        var controlConfirmed = false;
        _logger.LogInformation("控制命令已受理：CommandId={CommandId}, Actor={Actor}, DeviceId={DeviceId}, PointId={PointId}, ConnectionVersion={ConnectionVersion}",
            commandId, actor ?? "unknown", device.Id, dataPoint.Id, device.Connection?.ConfigurationVersion ?? 0);

        try
        {
            // 采集任务运行时复用其策略实例和 TCP 连接；ConnectAsync 对已连接设备是幂等的。
            await strategy.ConnectAsync(device, cancellationToken);
            await EnsureControlConfigurationCurrentAsync(targetSnapshot, cancellationToken);

            if (DateTimeOffset.UtcNow >= deadline)
                throw new OperationCanceledException("控制命令在写入前已超过有效截止时间。", cancellationToken);
            writeStarted = true;
            try
            {
                if (strategy is IVersionedControlStrategy versionedStrategy)
                    await versionedStrategy.WriteAsync(dataPoint, normalizedValue, targetSnapshot.ConnectionVersion, cancellationToken);
                else
                    await strategy.WriteAsync(dataPoint, normalizedValue, cancellationToken);
            }
            catch (Exception ex)
            {
                throw new UnknownControlOutcomeException(
                    $"控制命令 {commandId} 已进入设备写入阶段，响应未能确认且设备是否执行未知；请先读取设备当前值，再决定是否重新下发。", ex);
            }

            CollectedData? readBack = null;
            try
            {
                var readResult = await strategy.ReadBatchCompatibleAsync([dataPoint], cancellationToken);
                readBack = readResult.Values.FirstOrDefault();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await _collectionService.OverrideDataPointValueAsync(dataPoint, null, device.Code, DataQuality.Bad, controlOperation);
                throw new UnknownControlOutcomeException("Write completed, but read-back failed; the device value is unconfirmed. Read the current device value before retrying.", ex);
            }

            actualValue = readBack?.Value;
            var quality = actualValue == null ? DataQuality.Bad : readBack!.Quality;
            await _collectionService.OverrideDataPointValueAsync(dataPoint, actualValue, device.Code, quality, controlOperation);
            if (quality != DataQuality.Good)
                throw new UnknownControlOutcomeException("Write completed, but read-back quality is not Good; the device value is unconfirmed. Read the current device value before retrying.");

            var rawReadBack = readBack!.RawValue;
            if (rawReadBack is null)
                throw new UnknownControlOutcomeException("Write completed, but the driver did not provide a trustworthy raw read-back; the device value is unconfirmed.");
            if (!ControlValueMatches(dataPoint, normalizedValue, rawReadBack))
            {
                object? engineeringValue = null;
                if (ControlPolicyValidator.IsNumeric(dataPoint.DataType))
                    engineeringValue = ControlPolicyValidator.ToEngineeringValue(dataPoint, ControlValueNormalizer.Normalize(dataPoint, rawReadBack));
                throw new ControlValueMismatchException(
                    "设备已响应写入，但可信原始回读值与目标不一致；请核对设备当前状态。",
                    ToAuditValue(dataPoint.DataType, normalizedValue),
                    ToAuditValue(dataPoint.DataType, rawReadBack),
                    engineeringValue,
                    dataPoint.Unit,
                    readBack.Timestamp);
            }
            controlConfirmed = true;
        }
        catch (UnknownControlOutcomeException)
        {
            throw;
        }
        catch (ControlValueMismatchException)
        {
            // 可信 Good 回读与目标不符是可核对的 Mismatch，不能被后面的写入阶段异常规则降为 Unknown。
            throw;
        }
        catch (OperationCanceledException ex) when (writeStarted && !controlConfirmed)
        {
            throw new UnknownControlOutcomeException(
                $"控制命令 {commandId} 在写入过程中取消，设备是否执行未知；请先读取设备当前值，再决定是否重新下发。", ex);
        }
        catch (Exception ex) when (writeStarted)
        {
            throw new UnknownControlOutcomeException(
                $"控制命令 {commandId} 在写入阶段失败，设备是否执行未知；请先读取设备当前值，再决定是否重新下发。", ex);
        }
        catch (Exception ex) when (ex is SocketException or IOException && ex is not DeviceCommunicationException)
        {
            throw new DeviceCommunicationException("设备通信失败，请检查设备连接和从站配置", ex);
        }
        finally
        {
            // 采集任务拥有连接生命周期。没有采集任务时，控制请求负责释放临时连接。
            try
            {
                if (!_collectionService.IsDeviceCollecting(device.Id))
                    await strategy.DisconnectAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to disconnect after point control: {Tag}", dataPoint.Tag);
            }

            try
            {
                await _strategyRegistry.ReleaseAsync(device.Protocol, device.Id, strategy);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to release strategy after point control: {Tag}", dataPoint.Tag);
            }
        }
        _logger.LogInformation(
            "控制命令已通过回读确认：CommandId={CommandId}, Actor={Actor}, Device={DeviceCode}, Tag={Tag}, ConnectionVersion={ConnectionVersion}",
            commandId,
            actor ?? "unknown",
            device.Code,
            dataPoint.Tag,
            device.Connection?.ConfigurationVersion ?? 0);

        return actualValue;
    }

    /// <summary>
    /// 按点位编码定位可控点位并执行设备写入。
    /// </summary>
    public async Task<(DataPoint DataPoint, object? Value)> ControlByTagAsync(
        string tag,
        object? value,
        CancellationToken cancellationToken = default,
        string? actor = null,
        string? commandId = null,
        ControlValueMode valueMode = ControlValueMode.Raw,
        DateTimeOffset? expiresAt = null)
    {
        commandId = NormalizeCommandId(commandId);
        actor = NormalizeActor(actor);

        var existingAudit = await _controlCommandAuditStore.GetByIdAsync(commandId, cancellationToken);
        if (existingAudit is not null)
        {
            var fingerprint = ComputeRequestFingerprint(
                existingAudit.DeviceId, existingAudit.DataPointId, tag, value, actor, valueMode, expiresAt);
            var legacyFingerprint = valueMode == ControlValueMode.Raw && expiresAt is null
                ? ComputeLegacyRequestFingerprint(existingAudit.DeviceId, existingAudit.DataPointId, tag, value, actor)
                : null;
            if (!string.Equals(existingAudit.RequestFingerprint, fingerprint, StringComparison.Ordinal) &&
                !string.Equals(existingAudit.RequestFingerprint, legacyFingerprint, StringComparison.Ordinal))
                throw new GatewayConflictException("CommandId 已用于不同的调用者、点位或控制值。");
            var replayPoint = await _dataPointRepository.GetFreshByIdAsync(existingAudit.DataPointId, cancellationToken)
                ?? new DataPoint { Id = existingAudit.DataPointId, DeviceId = existingAudit.DeviceId, Tag = existingAudit.Tag };
            return (replayPoint, ReplayExistingCommand(existingAudit));
        }

        var dataPoint = await _dataPointRepository.GetFreshByTagAsync(tag, cancellationToken)
            ?? throw new GatewayNotFoundException($"Data point Tag='{tag}' was not found");

        var actualValue = await ControlAsync(
            dataPoint.DeviceId, dataPoint.Id, value, cancellationToken, actor, commandId, tag, valueMode, expiresAt);
        return (dataPoint, actualValue);
    }

    /// <summary>以稳定键避免浏览器或网络重试再次下发同一条物理控制命令。</summary>
    private static object? ReplayExistingCommand(ControlCommandAudit audit) => audit.Status switch
    {
        "Confirmed" when audit.ResultValueJson is not null => JsonSerializer.Deserialize<object>(audit.ResultValueJson),
        "Mismatch" => throw ReplayMismatch(audit),
        "Rejected" => throw new InvalidOperationException(audit.FailureMessage ?? "同一命令此前已被拒绝。"),
        "Unknown" or "Writing" => throw new UnknownControlOutcomeException(
            audit.FailureMessage ?? "同一命令已登记但结果未确认；请读取设备当前值，禁止自动重发。"),
        _ => throw new InvalidOperationException("控制命令审计状态无效，已拒绝重复下发。")
    };

    private static ControlValueMismatchException ReplayMismatch(ControlCommandAudit audit)
    {
        try
        {
            using var evidence = JsonDocument.Parse(audit.ResultValueJson ?? "{}");
            var root = evidence.RootElement;
            return new ControlValueMismatchException(
                audit.FailureMessage ?? "同一命令已执行，但回读值与目标不一致。",
                root.TryGetProperty("targetRawValue", out var target) ? target.Clone() : null,
                root.TryGetProperty("actualRawValue", out var actual) ? actual.Clone() : null,
                root.TryGetProperty("actualEngineeringValue", out var engineering) ? engineering.Clone() : null,
                root.TryGetProperty("unit", out var unit) ? unit.GetString() : null,
                root.TryGetProperty("readBackAt", out var readBackAt) && readBackAt.TryGetDateTime(out var timestamp) ? timestamp : null);
        }
        catch (JsonException)
        {
            return new ControlValueMismatchException(audit.FailureMessage ?? "同一命令已执行，但回读值与目标不一致。");
        }
    }

    private async Task<bool> TryUpdateAuditAsync(
        string commandId,
        string status,
        string tag,
        string? targetFingerprint,
        string? targetValueJson,
        string? resultValueJson,
        string? failureCode,
        string? failureMessage)
    {
        using var auditDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await _controlCommandAuditStore.UpdateAsync(
                commandId, status, tag, targetFingerprint, targetValueJson, resultValueJson,
                failureCode, failureMessage is { Length: > 500 } ? failureMessage[..500] : failureMessage,
                auditDeadline.Token);
            return true;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "控制命令 {CommandId} 的终态审计未能提交；数据库保留状态须在恢复时按 Unknown 处理", commandId);
            return false;
        }
    }

    private static string NormalizeCommandId(string? commandId)
    {
        if (string.IsNullOrWhiteSpace(commandId))
            return Guid.NewGuid().ToString("N");

        var normalized = commandId.Trim();
        if (normalized.Length > 64 || normalized.Any(character =>
                !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_' and not '.' and not ':'))
            throw new ArgumentException("CommandId 只能包含字母、数字、点、下划线、冒号或连字符，且长度不超过 64。", nameof(commandId));
        return normalized;
    }

    private static string NormalizeActor(string? actor)
    {
        var normalized = string.IsNullOrWhiteSpace(actor) ? "unknown" : actor.Trim();
        return normalized.Length <= 256 ? normalized : normalized[..256];
    }

    private static string ComputeRequestFingerprint(
        int deviceId, int dataPointId, string? tag, object? value, string actor,
        ControlValueMode valueMode, DateTimeOffset? expiresAt)
    {
        var request = JsonSerializer.Serialize(new
        {
            fingerprintVersion = 2,
            deviceId,
            dataPointId,
            tag,
            actor,
            valueMode,
            expiresAt = expiresAt?.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            valueType = value?.GetType().FullName,
            value = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request)));
    }

    /// <summary>旧版命令指纹只对 Raw 且未设置截止时间的请求兼容，避免历史命令重放触发新物理写入。</summary>
    private static string ComputeLegacyRequestFingerprint(int deviceId, int dataPointId, string? tag, object? value, string actor)
    {
        var request = JsonSerializer.Serialize(new
        {
            deviceId,
            dataPointId,
            tag,
            actor,
            valueType = value?.GetType().FullName,
            value = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request)));
    }

    private static string ComputeControlTargetFingerprint(ControlTargetSnapshot snapshot) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(snapshot))));

    private async Task EnsureControlConfigurationCurrentAsync(ControlTargetSnapshot original, CancellationToken cancellationToken)
    {
        var currentDevice = await _deviceRepository.GetFreshByIdAsync(original.DeviceId, cancellationToken);
        var currentPoint = await _dataPointRepository.GetFreshByIdAsync(original.DataPointId, cancellationToken);
        if (currentDevice is null || currentPoint is null || !currentDevice.IsEnabled ||
            !currentPoint.IsEnabled || !currentPoint.IsControllable || currentPoint.DeviceId != original.DeviceId ||
            currentDevice.Protocol != original.Protocol || currentDevice.ConnectionId != original.ConnectionId ||
            !string.Equals(currentDevice.DriverId, original.DriverId, StringComparison.Ordinal) ||
            !string.Equals(currentDevice.Address, original.DeviceAddress, StringComparison.OrdinalIgnoreCase) ||
            currentDevice.Port != original.Port || currentDevice.ModbusMode != original.ModbusMode ||
            currentDevice.ModbusBaudRate != original.BaudRate || currentDevice.ModbusDataBits != original.DataBits ||
            currentDevice.ModbusParity != original.Parity || currentDevice.ModbusStopBits != original.StopBits ||
            GetConnectionVersion(currentDevice) != original.ConnectionVersion ||
            !string.Equals(ComputeConnectionFingerprint(currentDevice), original.ConnectionFingerprint, StringComparison.Ordinal) ||
            !string.Equals(currentPoint.Tag, original.PointTag, StringComparison.Ordinal) ||
            !string.Equals(currentPoint.Address, original.PointAddress, StringComparison.Ordinal) ||
            currentPoint.DataType != original.DataType || currentPoint.RegisterLength != original.RegisterLength ||
            currentPoint.ModbusSlaveId != original.SlaveId || currentPoint.ModbusByteOrder != original.ByteOrder ||
            currentPoint.Scale != original.Scale || currentPoint.Offset != original.Offset ||
            currentPoint.ControlPolicyConfirmed != original.ControlPolicyConfirmed ||
            currentPoint.ControlPolicyVersion != original.ControlPolicyVersion ||
            !string.Equals(currentPoint.ControlMin, original.ControlMin, StringComparison.Ordinal) ||
            !string.Equals(currentPoint.ControlMax, original.ControlMax, StringComparison.Ordinal) ||
            !string.Equals(currentPoint.ControlTolerance, original.ControlTolerance, StringComparison.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("控制期间设备或点位配置已变化，请刷新配置后重新提交命令。");
        }
    }

    private static int GetConnectionVersion(Device device) =>
        device.Connection?.ConfigurationVersion ??
        (device.Protocol == CollectionProtocol.Modbus ? Math.Max(device.Id, 1) : 0);

    /// <summary>将设备原始回读值归一化后与目标比较；当前浮点策略采用零容差精确确认。</summary>
    private static bool ControlValueMatches(DataPoint point, object expected, object actual)
    {
        var normalizedActual = ControlValueNormalizer.Normalize(point, actual);
        return ControlPolicyValidator.IsWithinTolerance(point, expected, normalizedActual);
    }

    /// <summary>将 64 位原始证据写为精确十进制文本，保证浏览器与历史审计均不经过浮点数。</summary>
    private static object? ToAuditValue(DataValueType type, object? value) =>
        type is DataValueType.Int64 or DataValueType.UInt64
            ? Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)
            : value;

    /// <summary>对连接和驱动配置计算不可逆指纹，凭证只进入哈希计算且不写入日志。</summary>
    private static string ComputeConnectionFingerprint(Device device)
    {
        var connection = device.Connection;
        var configuration = JsonSerializer.Serialize(new
        {
            device.DriverId,
            device.Protocol,
            device.Address,
            device.Port,
            device.ModbusMode,
            device.ModbusBaudRate,
            device.ModbusDataBits,
            device.ModbusParity,
            device.ModbusStopBits,
            ConnectionId = connection?.Id,
            ConnectionDriverId = connection?.DriverId,
            ConnectionProtocol = connection?.Protocol,
            ConnectionAddress = connection?.Address,
            ConnectionPort = connection?.Port,
            ConnectionTimeoutMs = connection?.TimeoutMs,
            ConnectionConfigurationVersion = connection?.ConfigurationVersion,
            ConnectionConfigurationJson = connection?.ConfigurationJson,
            ConnectionModbusMode = connection?.ModbusMode,
            ConnectionModbusBaudRate = connection?.ModbusBaudRate,
            ConnectionModbusDataBits = connection?.ModbusDataBits,
            ConnectionModbusParity = connection?.ModbusParity,
            ConnectionModbusStopBits = connection?.ModbusStopBits
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(configuration)));
    }

    /// <summary>控制开始时复制设备与点位映射，供进入物理通信前检测配置重载。</summary>
    private sealed record ControlTargetSnapshot(
        int DeviceId,
        int DataPointId,
        CollectionProtocol Protocol,
        int? ConnectionId,
        string DriverId,
        string ConnectionFingerprint,
        string DeviceAddress,
        int? Port,
        ModbusConnectionMode ModbusMode,
        int BaudRate,
        int DataBits,
        ModbusParity Parity,
        ModbusStopBits StopBits,
        int ConnectionVersion,
        string PointTag,
        string PointAddress,
        DataValueType DataType,
        byte RegisterLength,
        byte? SlaveId,
        ModbusByteOrder? ByteOrder,
        double Scale,
        double Offset,
        string? ControlMin,
        string? ControlMax,
        string? ControlTolerance,
        bool ControlPolicyConfirmed,
        int ControlPolicyVersion)
    {
        public static ControlTargetSnapshot From(Device device, DataPoint point) => new(
            device.Id, point.Id, device.Protocol, device.ConnectionId, device.DriverId, ComputeConnectionFingerprint(device), device.Address, device.Port,
            device.ModbusMode, device.ModbusBaudRate, device.ModbusDataBits, device.ModbusParity,
            device.ModbusStopBits, GetConnectionVersion(device), point.Tag, point.Address,
            point.DataType, point.RegisterLength, point.ModbusSlaveId, point.ModbusByteOrder, point.Scale, point.Offset,
            point.ControlMin, point.ControlMax, point.ControlTolerance, point.ControlPolicyConfirmed, point.ControlPolicyVersion);
    }
}
