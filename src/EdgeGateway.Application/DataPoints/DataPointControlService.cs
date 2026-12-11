using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Exceptions;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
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

    public async Task<object?> ControlAsync(int deviceId, int dataPointId, object? value, CancellationToken cancellationToken = default)
    {
        var dataPoint = await _dataPointRepository.GetByIdAsync(dataPointId)
            ?? throw new GatewayNotFoundException($"Data point ID={dataPointId} was not found");

        if (dataPoint.DeviceId != deviceId)
            throw new GatewayNotFoundException($"Data point ID={dataPointId} does not belong to device ID={deviceId}");

        if (!dataPoint.IsEnabled)
            throw new InvalidOperationException("The target data point is disabled");

        if (!dataPoint.IsControllable)
            throw new InvalidOperationException("The target data point is not controllable");

        var device = await _deviceRepository.GetByIdAsync(deviceId)
            ?? throw new GatewayNotFoundException($"Device ID={deviceId} was not found");

        if (!device.IsEnabled)
            throw new InvalidOperationException("The target device is disabled");

        var strategy = _strategyRegistry.Resolve(device);
        object? actualValue = null;

        try
        {
            // 采集任务运行时复用其策略实例和 TCP 连接；ConnectAsync 对已连接设备是幂等的。
            await strategy.ConnectAsync(device, cancellationToken);
            await strategy.WriteAsync(dataPoint, value, cancellationToken);

            CollectedData? readBack = null;
            try
            {
                var readResult = await strategy.ReadBatchCompatibleAsync([dataPoint], cancellationToken);
                readBack = readResult.Values.FirstOrDefault();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await _collectionService.OverrideDataPointValueAsync(dataPoint, null, device.Code, DataQuality.Bad);
                if (ex is TimeoutException) throw new TimeoutException("Write completed, but read-back timed out; the device value is unconfirmed.", ex);
                throw new DeviceCommunicationException("Write completed, but read-back failed; the device value is unconfirmed.", ex);
            }

            actualValue = readBack?.Value;
            var quality = actualValue == null ? DataQuality.Bad : readBack!.Quality;
            await _collectionService.OverrideDataPointValueAsync(dataPoint, actualValue, device.Code, quality);
            if (quality != DataQuality.Good)
                throw new DeviceCommunicationException("Write completed, but read-back quality is not Good; the device value is unconfirmed.");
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
            "Point control succeeded: Device={DeviceCode}, Tag={Tag}, Value={Value}",
            device.Code,
            dataPoint.Tag,
            actualValue);

        return actualValue;
    }

    public async Task<(DataPoint DataPoint, object? Value)> ControlByTagAsync(string tag, object? value, CancellationToken cancellationToken = default)
    {
        var dataPoint = await _dataPointRepository.GetByTagAsync(tag)
            ?? throw new GatewayNotFoundException($"Data point Tag='{tag}' was not found");

        var actualValue = await ControlAsync(dataPoint.DeviceId, dataPoint.Id, value, cancellationToken);
        return (dataPoint, actualValue);
    }
}
