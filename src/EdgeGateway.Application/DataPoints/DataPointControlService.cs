// 业务说明：本应用模块编排点位配置、实时值、诊断与控制的业务流程，集中执行规则校验并通过抽象接口调用运行能力。
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Exceptions;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Modbus;
using System.Globalization;
using System.Net.Sockets;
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
    private readonly ILogger<DataPointControlService> _logger;

    public DataPointControlService(
        IDataPointRepository dataPointRepository,
        IDeviceRepository deviceRepository,
        ICollectionStrategyRegistry strategyRegistry,
        IDataCollectionRuntime collectionService,
        ILogger<DataPointControlService> logger)
    {
        _dataPointRepository = dataPointRepository;
        _deviceRepository = deviceRepository;
        _strategyRegistry = strategyRegistry;
        _collectionService = collectionService;
        _logger = logger;
    }

    /// <summary>
    /// 检查设备和点位控制条件后，将目标值写入设备并返回实际结果。
    /// </summary>
    public async Task<object?> ControlAsync(int deviceId, int dataPointId, object? value, CancellationToken cancellationToken = default, string? actor = null)
    {
        using var controlOperation = _collectionService.BeginControlOperation(deviceId);
        var commandId = Guid.NewGuid().ToString("N");
        using var commandDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        commandDeadline.CancelAfter(TimeSpan.FromSeconds(30));
        cancellationToken = commandDeadline.Token;
        var dataPoint = await _dataPointRepository.GetByIdAsync(dataPointId)
            ?? throw new GatewayNotFoundException($"Data point ID={dataPointId} was not found");

        if (dataPoint.DeviceId != deviceId)
            throw new GatewayNotFoundException($"Data point ID={dataPointId} does not belong to device ID={deviceId}");

        if (!dataPoint.IsEnabled)
            throw new InvalidOperationException("The target data point is disabled");

        if (!dataPoint.IsControllable)
            throw new InvalidOperationException("The target data point is not controllable");

        ValidateControlValue(dataPoint, value);

        var device = await _deviceRepository.GetByIdAsync(deviceId)
            ?? throw new GatewayNotFoundException($"Device ID={deviceId} was not found");

        if (!device.IsEnabled)
            throw new InvalidOperationException("The target device is disabled");

        // 必须在连接和设备通信开始前复制目标配置；仓储可能返回可变跟踪实体，不能用原对象比较热更新后的值。
        var targetSnapshot = ControlTargetSnapshot.From(device, dataPoint);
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

            writeStarted = true;
            try
            {
                if (strategy is IVersionedControlStrategy versionedStrategy)
                    await versionedStrategy.WriteAsync(dataPoint, value, targetSnapshot.ConnectionVersion, cancellationToken);
                else
                    await strategy.WriteAsync(dataPoint, value, cancellationToken);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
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
            controlConfirmed = true;
        }
        catch (UnknownControlOutcomeException)
        {
            throw;
        }
        catch (OperationCanceledException ex) when (writeStarted && !controlConfirmed)
        {
            throw new UnknownControlOutcomeException(
                $"控制命令 {commandId} 在写入过程中取消，设备是否执行未知；请先读取设备当前值，再决定是否重新下发。", ex);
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
    public async Task<(DataPoint DataPoint, object? Value)> ControlByTagAsync(string tag, object? value, CancellationToken cancellationToken = default, string? actor = null)
    {
        var dataPoint = await _dataPointRepository.GetByTagAsync(tag)
            ?? throw new GatewayNotFoundException($"Data point Tag='{tag}' was not found");

        var actualValue = await ControlAsync(dataPoint.DeviceId, dataPoint.Id, value, cancellationToken, actor);
        return (dataPoint, actualValue);
    }

    private async Task EnsureControlConfigurationCurrentAsync(ControlTargetSnapshot original, CancellationToken cancellationToken)
    {
        var currentDevice = await _deviceRepository.GetByIdAsync(original.DeviceId);
        var currentPoint = await _dataPointRepository.GetByIdAsync(original.DataPointId);
        if (currentDevice is null || currentPoint is null || !currentDevice.IsEnabled ||
            !currentPoint.IsEnabled || !currentPoint.IsControllable || currentPoint.DeviceId != original.DeviceId ||
            currentDevice.Protocol != original.Protocol || currentDevice.ConnectionId != original.ConnectionId ||
            !string.Equals(currentDevice.Address, original.DeviceAddress, StringComparison.OrdinalIgnoreCase) ||
            currentDevice.Port != original.Port || currentDevice.ModbusMode != original.ModbusMode ||
            currentDevice.ModbusBaudRate != original.BaudRate || currentDevice.ModbusDataBits != original.DataBits ||
            currentDevice.ModbusParity != original.Parity || currentDevice.ModbusStopBits != original.StopBits ||
            GetConnectionVersion(currentDevice) != original.ConnectionVersion ||
            !string.Equals(currentPoint.Address, original.PointAddress, StringComparison.Ordinal) ||
            currentPoint.DataType != original.DataType || currentPoint.RegisterLength != original.RegisterLength ||
            currentPoint.ModbusSlaveId != original.SlaveId || currentPoint.ModbusByteOrder != original.ByteOrder)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("控制期间设备或点位配置已变化，请刷新配置后重新提交命令。");
        }
    }

    private static int GetConnectionVersion(Device device) =>
        device.Connection?.ConfigurationVersion ??
        (device.Protocol == CollectionProtocol.Modbus ? Math.Max(device.Id, 1) : 0);

    /// <summary>在建立设备连接前拒绝空值及不能安全表示的浮点目标值，避免无效写入到达驱动。</summary>
    private static void ValidateControlValue(DataPoint point, object? value)
    {
        if (value is null)
            throw new InvalidOperationException("Write value cannot be null.");

        if (point.DataType == DataValueType.Float32)
        {
            var normalized = Convert.ToSingle(value, CultureInfo.InvariantCulture);
            if (!float.IsFinite(normalized))
                throw new InvalidOperationException("Float32 control values must be finite and within the supported range.");
        }
        else if (point.DataType == DataValueType.Float64)
        {
            var normalized = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            if (!double.IsFinite(normalized))
                throw new InvalidOperationException("Float64 control values must be finite.");
        }
    }

    /// <summary>控制开始时复制设备与点位映射，供进入物理通信前检测配置重载。</summary>
    private sealed record ControlTargetSnapshot(
        int DeviceId,
        int DataPointId,
        CollectionProtocol Protocol,
        int? ConnectionId,
        string DeviceAddress,
        int? Port,
        ModbusConnectionMode ModbusMode,
        int BaudRate,
        int DataBits,
        ModbusParity Parity,
        ModbusStopBits StopBits,
        int ConnectionVersion,
        string PointAddress,
        DataValueType DataType,
        byte RegisterLength,
        byte? SlaveId,
        ModbusByteOrder? ByteOrder)
    {
        public static ControlTargetSnapshot From(Device device, DataPoint point) => new(
            device.Id, point.Id, device.Protocol, device.ConnectionId, device.Address, device.Port,
            device.ModbusMode, device.ModbusBaudRate, device.ModbusDataBits, device.ModbusParity,
            device.ModbusStopBits, GetConnectionVersion(device), point.Address,
            point.DataType, point.RegisterLength, point.ModbusSlaveId, point.ModbusByteOrder);
    }
}
