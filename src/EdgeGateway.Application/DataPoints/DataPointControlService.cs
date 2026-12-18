// 业务说明：本应用模块编排点位配置、实时值、诊断与控制的业务流程，集中执行规则校验并通过抽象接口调用运行能力。
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Configuration;
using EdgeGateway.Application.Exceptions;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Modbus;
using System.Net.Sockets;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EdgeGateway.Application.DataPoints;

/// <summary>
/// 点位控制服务。
/// 负责校验设备与点位状态，调用对应协议策略执行写入，并刷新实时快照。
/// </summary>
public class DataPointControlService
{
    private static readonly JsonSerializerOptions ControlResultJsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IDataPointRepository _dataPointRepository;
    private readonly IDeviceRepository _deviceRepository;
    private readonly ICollectionStrategyRegistry _strategyRegistry;
    private readonly IDataCollectionRuntime _collectionService;
    private readonly IControlCommandAuditStore _controlCommandAuditStore;
    private readonly ILogger<DataPointControlService> _logger;
    private readonly string _gatewayId;

    public DataPointControlService(
        IDataPointRepository dataPointRepository,
        IDeviceRepository deviceRepository,
        ICollectionStrategyRegistry strategyRegistry,
        IDataCollectionRuntime collectionService,
        IControlCommandAuditStore controlCommandAuditStore,
        ILogger<DataPointControlService> logger,
        IOptions<GatewayOptions> gatewayOptions)
    {
        _dataPointRepository = dataPointRepository;
        _deviceRepository = deviceRepository;
        _strategyRegistry = strategyRegistry;
        _collectionService = collectionService;
        _controlCommandAuditStore = controlCommandAuditStore;
        _logger = logger;
        _gatewayId = gatewayOptions.Value.Identity.Id;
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
        DateTimeOffset? expiresAt = null) =>
        (await ControlWithResultAsync(deviceId, dataPointId, value, cancellationToken, actor, commandId, requestedTag, valueMode, expiresAt)).DisplayValue;

    /// <summary>执行一次设备控制并返回与审计一致的类型化原值、工程值和真实回读证据。</summary>
    public async Task<ControlExecutionResult> ControlWithResultAsync(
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
            GatewayId = _gatewayId,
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
            return ReplayExistingCommandResult(audit);
        }

        ControlExecutionResult? attemptedResult = null;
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

            var executionResult = await ExecuteControlAsync(
                deviceId, dataPointId, value, commandId, requestFingerprint, audit.CreatedAt, cancellationToken,
                actor, requestedTag, valueMode, deadline);
            attemptedResult = executionResult;
            try
            {
                await _controlCommandAuditStore.UpdateAsync(
                    commandId, "Confirmed", requestedTag ?? audit.Tag, null, null,
                    JsonSerializer.Serialize(executionResult, ControlResultJsonOptions), null, null, cancellationToken);
            }
            catch (Exception exception)
            {
                throw new UnknownControlOutcomeException(
                    "设备回读已匹配，但审计库未能确认命令结果；请先读取设备当前值，再决定是否重新提交。", exception);
            }
            return executionResult;
        }
        catch (UnknownControlOutcomeException exception)
        {
            var evidence = attemptedResult is null
                ? CreatePartialResult(audit, requestFingerprint, valueMode, "Unknown", "CONTROL_OUTCOME_UNKNOWN", exception.Message)
                : attemptedResult with
                {
                    Outcome = "Unknown",
                    FailureCode = "CONTROL_OUTCOME_UNKNOWN",
                    FailureMessage = exception.Message
                };
            _ = await TryUpdateAuditAsync(commandId, "Unknown", requestedTag ?? audit.Tag, null, null,
                JsonSerializer.Serialize(evidence, ControlResultJsonOptions), "CONTROL_OUTCOME_UNKNOWN", exception.Message);
            throw;
        }
        catch (ControlValueMismatchException exception)
        {
            var mismatchEvidence = exception.ExecutionResult is { } result
                ? JsonSerializer.Serialize(result, ControlResultJsonOptions)
                : JsonSerializer.Serialize(new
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
            var evidence = CreatePartialResult(audit, requestFingerprint, valueMode, "Rejected", "CONTROL_REJECTED", exception.Message);
            _ = await TryUpdateAuditAsync(commandId, "Rejected", requestedTag ?? audit.Tag, null, null,
                JsonSerializer.Serialize(evidence), "CONTROL_REJECTED", exception.Message);
            throw;
        }
    }

    private static ControlExecutionResult CreatePartialResult(
        ControlCommandAudit audit,
        string requestFingerprint,
        ControlValueMode valueMode,
        string outcome,
        string failureCode,
        string? failureMessage) => new(
        2, audit.CommandId, audit.DeviceId, audit.DataPointId, audit.Tag, null, valueMode, null, outcome,
        requestFingerprint, audit.TargetFingerprint, 0, 0, null, null, null, null, null, null, null,
        new DateTimeOffset(DateTime.SpecifyKind(audit.CreatedAt, DateTimeKind.Utc)), null,
        DateTimeOffset.UtcNow, failureCode, failureMessage, "Partial");

    private async Task<ControlExecutionResult> ExecuteControlAsync(
        int deviceId,
        int dataPointId,
        object? value,
        string commandId,
        string requestFingerprint,
        DateTime auditCreatedAt,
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

        var device = await _deviceRepository.GetFreshByIdAsync(deviceId, cancellationToken)
            ?? throw new GatewayNotFoundException($"Device ID={deviceId} was not found");

        if (device.Protocol == CollectionProtocol.Modbus)
        {
            var formatError = ModbusPointConfiguration.Normalize(dataPoint);
            if (formatError is not null)
                throw new InvalidOperationException(formatError);
        }

        var normalizedValue = ControlValueNormalizer.Normalize(dataPoint, value, valueMode);
        var targetEngineeringValue = ControlPolicyValidator.ValidateTarget(dataPoint, normalizedValue);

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
        ControlExecutionResult? confirmedResult = null;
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

            var writeCompletedTimestamp = Stopwatch.GetTimestamp();
            CollectedData readBack;
            try
            {
                // 确认必须来自本次主动轮询；订阅缓存或旧版无身份回调不能证明设备当前值。
                if (strategy is not IPollingReader activeReader)
                    throw new InvalidOperationException("当前驱动没有提供可用于控制确认的主动读取能力。");

                var readStartedTimestamp = Stopwatch.GetTimestamp();
                var readResult = await activeReader.ReadBatchAsync([dataPoint], cancellationToken);
                var readCompletedTimestamp = Stopwatch.GetTimestamp();
                var evidenceError = ValidateReadBackEvidence(
                    readResult, device.Id, dataPoint, writeCompletedTimestamp, readStartedTimestamp, readCompletedTimestamp);
                if (evidenceError is not null)
                    throw new InvalidDataException(evidenceError);

                readBack = readResult.Values[0];
                // 再次读取服务端配置快照，确保回读期间连接和目标代际没有切换。
                await EnsureControlConfigurationCurrentAsync(targetSnapshot, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new UnknownControlOutcomeException("Write completed, but read-back failed; the device value is unconfirmed. Read the current device value before retrying.", ex);
            }

            actualValue = readBack.Value;
            var quality = readBack.Quality;
            var rawReadBack = readBack.RawValue!;
            var actualEngineeringValue = ControlPolicyValidator.IsNumeric(dataPoint.DataType)
                ? ControlPolicyValidator.ToEngineeringValue(dataPoint, ControlValueNormalizer.Normalize(dataPoint, rawReadBack)).ToString(System.Globalization.CultureInfo.InvariantCulture)
                : null;
            var readBackAt = new DateTimeOffset(readBack.Timestamp);
            // 只有完整身份、Good 质量和可解析原始值的回读才允许覆盖实时快照。
            await _collectionService.OverrideDataPointValueAsync(dataPoint, readBack, device.Code, controlOperation);
            if (!ControlValueMatches(dataPoint, normalizedValue, rawReadBack))
            {
                var mismatchResult = new ControlExecutionResult(
                    2, commandId, device.Id, dataPoint.Id, dataPoint.Tag, dataPoint.DataType, valueMode, dataPoint.Unit,
                    "Mismatch", requestFingerprint, targetFingerprint, targetSnapshot.ControlPolicyVersion,
                    targetSnapshot.ConnectionVersion, ToAuditValue(dataPoint.DataType, value),
                    ToAuditValue(dataPoint.DataType, normalizedValue), targetEngineeringValue?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ToAuditValue(dataPoint.DataType, rawReadBack), actualEngineeringValue,
                    ToAuditValue(dataPoint.DataType, actualValue), quality.ToString(),
                    new DateTimeOffset(DateTime.SpecifyKind(auditCreatedAt, DateTimeKind.Utc)), readBackAt,
                    DateTimeOffset.UtcNow, "CONTROL_VALUE_MISMATCH", "设备可信回读与目标不一致。", "Complete");
                throw new ControlValueMismatchException(
                    "设备已响应写入，但可信原始回读值与目标不一致；请核对设备当前状态。",
                    ToAuditValue(dataPoint.DataType, normalizedValue),
                    ToAuditValue(dataPoint.DataType, rawReadBack),
                    actualEngineeringValue,
                    dataPoint.Unit,
                    readBack.Timestamp,
                    mismatchResult);
            }
            confirmedResult = new ControlExecutionResult(
                2, commandId, device.Id, dataPoint.Id, dataPoint.Tag, dataPoint.DataType, valueMode, dataPoint.Unit,
                "Confirmed", requestFingerprint, targetFingerprint, targetSnapshot.ControlPolicyVersion,
                targetSnapshot.ConnectionVersion, ToAuditValue(dataPoint.DataType, value),
                ToAuditValue(dataPoint.DataType, normalizedValue), targetEngineeringValue?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ToAuditValue(dataPoint.DataType, rawReadBack), actualEngineeringValue,
                ToAuditValue(dataPoint.DataType, actualValue), quality.ToString(),
                new DateTimeOffset(DateTime.SpecifyKind(auditCreatedAt, DateTimeKind.Utc)), readBackAt,
                DateTimeOffset.UtcNow, null, null, "Complete");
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

        return confirmedResult ?? throw new InvalidOperationException("控制命令已确认但缺少结构化回读结果。");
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
        var result = await ControlByTagWithResultAsync(tag, value, cancellationToken, actor, commandId, valueMode, expiresAt);
        // 此元组接口只为历史应用内部调用保留；Web API 使用上方快照结果，不读取当前配置来重算历史响应。
        var point = await _dataPointRepository.GetFreshByIdAsync(result.DataPointId, cancellationToken)
            ?? new DataPoint { Id = result.DataPointId, DeviceId = result.DeviceId, Tag = result.Tag };
        return (point, result.DisplayValue);
    }

    /// <summary>按 Tag 控制并返回结构化结果；相同命令重放直接来自审计快照。</summary>
    public async Task<ControlExecutionResult> ControlByTagWithResultAsync(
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
            return ReplayExistingCommandResult(existingAudit);
        }

        var dataPoint = await _dataPointRepository.GetFreshByTagAsync(tag, cancellationToken)
            ?? throw new GatewayNotFoundException($"Data point Tag='{tag}' was not found");
        return await ControlWithResultAsync(
            dataPoint.DeviceId, dataPoint.Id, value, cancellationToken, actor, commandId, tag, valueMode, expiresAt);
    }

    /// <summary>按状态重放完整历史证据；旧标量只能作为明确标记的部分显示值返回。</summary>
    private static ControlExecutionResult ReplayExistingCommandResult(ControlCommandAudit audit) => audit.Status switch
    {
        "Confirmed" => ReplayConfirmed(audit),
        "Mismatch" => throw ReplayMismatch(audit),
        "Rejected" => throw new InvalidOperationException(audit.FailureMessage ?? "同一命令此前已被拒绝。"),
        "Unknown" or "Writing" => throw new UnknownControlOutcomeException(
            audit.FailureMessage ?? "同一命令已登记但结果未确认；请读取设备当前值，禁止自动重发。"),
        _ => throw new InvalidOperationException("控制命令审计状态无效，已拒绝重复下发。")
    };

    private static ControlExecutionResult ReplayConfirmed(ControlCommandAudit audit)
    {
        if (!string.IsNullOrWhiteSpace(audit.ResultValueJson))
        {
            try
            {
                using var document = JsonDocument.Parse(audit.ResultValueJson);
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("schemaVersion", out _))
                {
                    var stored = JsonSerializer.Deserialize<ControlExecutionResult>(audit.ResultValueJson, ControlResultJsonOptions);
                    if (stored is not null)
                        return stored with { IsReplay = true };
                }

                // 历史标量使用的是当时的显示值；不能据此推断原始寄存器值、单位或工程转换。
                var legacyDisplay = JsonSerializer.Deserialize<JsonElement>(audit.ResultValueJson);
                return new ControlExecutionResult(
                    1, audit.CommandId, audit.DeviceId, audit.DataPointId, audit.Tag, null, null, null,
                    "Confirmed", audit.RequestFingerprint, audit.TargetFingerprint, 0, 0, null,
                    ParseOptionalJson(audit.TargetValueJson), null, null, null, legacyDisplay, null,
                    new DateTimeOffset(DateTime.SpecifyKind(audit.CreatedAt, DateTimeKind.Utc)), null,
                    new DateTimeOffset(DateTime.SpecifyKind(audit.UpdatedAt, DateTimeKind.Utc)), null, null,
                    "Legacy", true);
            }
            catch (JsonException)
            {
                // 损坏历史证据不访问当前设备或点位；以缺失证据响应，避免猜测值语义。
            }
        }

        return new ControlExecutionResult(
            1, audit.CommandId, audit.DeviceId, audit.DataPointId, audit.Tag, null, null, null,
            "Confirmed", audit.RequestFingerprint, audit.TargetFingerprint, 0, 0, null,
            ParseOptionalJson(audit.TargetValueJson), null, null, null, null, null,
            new DateTimeOffset(DateTime.SpecifyKind(audit.CreatedAt, DateTimeKind.Utc)), null,
            new DateTimeOffset(DateTime.SpecifyKind(audit.UpdatedAt, DateTimeKind.Utc)), null, null,
            "Partial", true);
    }

    private static object? ParseOptionalJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<JsonElement>(json); }
        catch (JsonException) { return null; }
    }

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
            !string.Equals(ControlConnectionFingerprint.Compute(currentDevice), original.ConnectionFingerprint, StringComparison.Ordinal) ||
            !string.Equals(currentPoint.Tag, original.PointTag, StringComparison.Ordinal) ||
            !string.Equals(currentPoint.Address, original.PointAddress, StringComparison.Ordinal) ||
            currentPoint.DataType != original.DataType || currentPoint.RegisterLength != original.RegisterLength ||
            currentPoint.ModbusSlaveId != original.SlaveId || currentPoint.ModbusByteOrder != original.ByteOrder ||
            currentPoint.Scale != original.Scale || currentPoint.Offset != original.Offset ||
            !string.Equals(currentPoint.Unit, original.Unit, StringComparison.Ordinal) ||
            currentPoint.IsEnabled != original.PointEnabled || currentPoint.IsControllable != original.PointControllable ||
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

    /// <summary>确认一次写入后的主动回读结果具有唯一身份、可信质量和可解析的原始值。</summary>
    private static string? ValidateReadBackEvidence(
        CollectionResult result,
        int expectedDeviceId,
        DataPoint expectedPoint,
        long writeCompletedTimestamp,
        long readStartedTimestamp,
        long readCompletedTimestamp)
    {
        if (readStartedTimestamp < writeCompletedTimestamp || readCompletedTimestamp < readStartedTimestamp)
            return "主动回读没有发生在本次写入完成之后。";
        if (!result.ConnectionHealthy)
            return "回读期间设备连接未报告健康状态。";
        if (result.RequestedCount != 1 || result.SuccessCount != 1 || result.FailureCount != 0 || result.Values.Count != 1)
            return "回读结果不是目标点位的唯一成功样本。";

        var sample = result.Values[0];
        if (sample.DeviceId != expectedDeviceId || sample.DataPointId != expectedPoint.Id ||
            !string.Equals(sample.Tag, expectedPoint.Tag, StringComparison.Ordinal))
            return "回读样本的设备或点位身份与控制目标不一致。";
        if (sample.Quality != DataQuality.Good || sample.Value is null || sample.RawValue is null)
            return "回读样本缺失、质量不佳或没有原始协议值。";
        if (sample.Timestamp.Kind != DateTimeKind.Utc || sample.Timestamp == default)
            return "回读样本没有有效的 UTC 采样时间。";

        try
        {
            _ = ControlValueNormalizer.Normalize(expectedPoint, sample.RawValue);
        }
        catch (InvalidOperationException exception)
        {
            return $"回读原始值与点位数据类型不匹配：{exception.Message}";
        }
        catch (OverflowException)
        {
            return "回读原始值超出点位数据类型范围。";
        }

        if (sample.Value is double doubleValue && !double.IsFinite(doubleValue) ||
            sample.Value is float floatValue && !float.IsFinite(floatValue))
            return "回读显示值为非有限数值。";

        return null;
    }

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
        string? Unit,
        DataValueType DataType,
        byte RegisterLength,
        byte? SlaveId,
        ModbusByteOrder? ByteOrder,
        double Scale,
        double Offset,
        bool PointEnabled,
        bool PointControllable,
        string? ControlMin,
        string? ControlMax,
        string? ControlTolerance,
        int ControlPolicyVersion)
    {
        public static ControlTargetSnapshot From(Device device, DataPoint point) => new(
            device.Id, point.Id, device.Protocol, device.ConnectionId, device.DriverId, ControlConnectionFingerprint.Compute(device), device.Address, device.Port,
            device.ModbusMode, device.ModbusBaudRate, device.ModbusDataBits, device.ModbusParity,
            device.ModbusStopBits, GetConnectionVersion(device), point.Tag, point.Address, point.Unit,
            point.DataType, point.RegisterLength, point.ModbusSlaveId, point.ModbusByteOrder, point.Scale, point.Offset,
            point.IsEnabled, point.IsControllable, point.ControlMin, point.ControlMax, point.ControlTolerance, point.ControlPolicyVersion);
    }
}
