// 业务说明：本通信适配模块负责设备采集、数据处理与实时快照的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.DataPoints;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Infrastructure.Communication.Conversion;
using Microsoft.Extensions.Logging;

namespace EdgeGateway.Infrastructure.Communication.Simulator;

/// <summary>
/// 模拟采集策略。
/// 用于本地联调和演示环境，读操作返回随机值，写操作直接回显目标值。
/// </summary>
public class SimulatorCollectionStrategy : ICollectionStrategy, IPollingReader
{
    private readonly ILogger<SimulatorCollectionStrategy> _logger;
    private readonly Random _random = new();
    private readonly SimulatorValueStore _values;
    private Device? _currentDevice;

    public SimulatorCollectionStrategy(ILogger<SimulatorCollectionStrategy> logger, SimulatorValueStore values)
    {
        _logger = logger;
        _values = values;
    }

    public string ProtocolName => "Simulator";

    public bool IsConnected => _currentDevice != null;

    public Task ConnectAsync(Device device, CancellationToken cancellationToken = default)
    {
        _currentDevice = device;
        _logger.LogInformation("Simulator connected to device: {DeviceName}", device.Name);
        return Task.CompletedTask;
    }

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Simulator disconnected from device: {DeviceName}", _currentDevice?.Name);
        _currentDevice = null;
        return Task.CompletedTask;
    }

    public async Task ReadAsync(
        IEnumerable<DataPoint> dataPoints,
        Func<CollectedData, Task> callback,
        CancellationToken cancellationToken = default)
    {
        var result = await ReadBatchAsync(dataPoints.ToArray(), cancellationToken);
        foreach (var sample in result.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await callback(sample);
        }
    }

    public Task<CollectionResult> ReadBatchAsync(
        IReadOnlyList<DataPoint> dataPoints,
        CancellationToken cancellationToken = default)
    {
        if (_currentDevice == null)
            throw new InvalidOperationException("Device is not connected. Call ConnectAsync first.");

        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        var device = _currentDevice;
        var samples = new List<CollectedData>(dataPoints.Count);
        foreach (var dp in dataPoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // 模拟 10% 的坏质量数据，便于前端和规则链路联调
            var quality = _random.NextDouble() < 0.1 ? DataQuality.Bad : DataQuality.Good;

            object? value = quality == DataQuality.Bad ? null : dp.DataType switch
            {
                DataValueType.Bool => _random.Next(0, 2) == 1,
                DataValueType.Int16 => (short)_random.Next(-1000, 1000),
                DataValueType.Int32 => _random.Next(-100000, 100000),
                DataValueType.Float32 => Math.Round(_random.NextDouble() * 100, 2),
                DataValueType.Float64 => Math.Round(_random.NextDouble() * 1000, 4),
                DataValueType.String => $"simulated_{_random.Next(1000)}",
                _ => null
            };

            // 已写入的模拟寄存器稳定回读；未写入点仍保留随机采集行为。
            if (_values.TryRead(device.Id, dp.Id, out var writtenValue))
            {
                value = writtenValue;
                quality = DataQuality.Good;
            }

            samples.Add(new CollectedData
            {
                Tag = dp.Tag,
                DataPointName = dp.Name,
                DataPointId = dp.Id,
                DeviceId = device.Id,
                DeviceName = device.Code,
                Value = value,
                RawValue = value,
                Unit = dp.Unit,
                Quality = quality,
                Timestamp = DateTime.UtcNow
            });
        }

        _logger.LogDebug("Simulator collected {Count} data points", samples.Count);
        return Task.FromResult(CollectionResult.Create(
            samples,
            dataPoints.Count,
            IsConnected,
            System.Diagnostics.Stopwatch.GetElapsedTime(startedAt)));
    }

    public Task<object?> WriteAsync(DataPoint dataPoint, object? value, CancellationToken cancellationToken = default)
    {
        if (_currentDevice == null)
            throw new InvalidOperationException("Device is not connected. Call ConnectAsync first.");

        cancellationToken.ThrowIfCancellationRequested();
        value = ControlValueNormalizer.Normalize(dataPoint, value);
        _values.Write(_currentDevice.Id, dataPoint.Id, value);
        // 使用与真实协议相同的类型校验，并保存到共享模拟寄存器。
        _logger.LogInformation(
            "Simulator write succeeded: Device={DeviceName}, Tag={Tag}, Value={Value}",
            _currentDevice.Name,
            dataPoint.Tag,
            value);

        return Task.FromResult<object?>(value);
    }
}
