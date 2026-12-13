// 业务说明：本通信适配模块负责设备驱动能力、会话与宿主交互契约的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using System.Globalization;
using EdgeGateway.DriverSdk;
using EdgeGateway.DriverSdk.Models;

namespace EdgeGateway.Infrastructure.Communication.Simulator;

/// <summary>负责驱动能力、会话和宿主交互相关能力，并保持网关内部接口和领域语义一致。 原有设计说明：SDK implementation for deterministic simulator writes and changing sample values.</summary>
public sealed class SimulatorDriverFactory(SimulatorValueStore values) : IDriverFactory
{
    public string DriverId => "simulator";

    public ValueTask<IDriverSession> CreateSessionAsync(
        DriverConnectionContext connection,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!int.TryParse(connection.InstanceId, NumberStyles.None, CultureInfo.InvariantCulture, out var deviceId))
            throw new ArgumentException("Simulator 实例 ID 必须是设备整数 ID。", nameof(connection));

        return ValueTask.FromResult<IDriverSession>(new SimulatorDriverSession(deviceId, values));
    }
}
/// <summary>
/// 为模拟设备维护驱动会话，并提供可用于联调的采集和写入行为。
/// </summary>

internal sealed class SimulatorDriverSession(int deviceId, SimulatorValueStore values) : IDriverSession,
    IPollingReader,
    IDataPointWriter
{
    private bool _isConnected;

    public bool IsConnected => _isConnected;

    public Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _isConnected = true;
        return Task.CompletedTask;
    }

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _isConnected = false;
        return Task.CompletedTask;
    }

    public Task<DriverReadResult> ReadAsync(
        IReadOnlyList<DriverDataPoint> dataPoints,
        CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        var results = new List<DriverPointValue>(dataPoints.Count);
        foreach (var point in dataPoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!int.TryParse(point.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var pointId))
                throw new InvalidDataException($"Simulator 点位 ID 无效：{point.Id}");

            var quality = Random.Shared.NextDouble() < 0.1 ? DriverDataQuality.Bad : DriverDataQuality.Good;
            object? value = quality == DriverDataQuality.Bad ? null : CreateValue(point.DataType);
            if (values.TryRead(deviceId, pointId, out var storedValue))
            {
                value = storedValue;
                quality = DriverDataQuality.Good;
            }

            results.Add(new DriverPointValue(point.Id, value, quality, DateTimeOffset.UtcNow,
                quality == DriverDataQuality.Bad ? "模拟采集质量异常" : null,
                // 模拟器返回的 Value 就是协议原始值，显式提供给控制回读核验。
                RawValue: value));
        }

        return Task.FromResult(new DriverReadResult(
            results,
            dataPoints.Count,
            IsConnected,
            System.Diagnostics.Stopwatch.GetElapsedTime(startedAt)));
    }

    public Task<DriverWriteResult> WriteAsync(
        DriverDataPoint dataPoint,
        object? targetValue,
        CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        cancellationToken.ThrowIfCancellationRequested();
        if (!int.TryParse(dataPoint.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var pointId))
            throw new InvalidDataException($"Simulator 点位 ID 无效：{dataPoint.Id}");
        if (targetValue is null)
            throw new ArgumentNullException(nameof(targetValue));

        values.Write(deviceId, pointId, targetValue);
        return Task.FromResult(new DriverWriteResult(true, targetValue));
    }

    public ValueTask DisposeAsync()
    {
        _isConnected = false;
        return ValueTask.CompletedTask;
    }

    private void EnsureConnected()
    {
        if (!IsConnected)
            throw new InvalidOperationException("Simulator 尚未连接。");
    }

    private static object? CreateValue(string dataType) => dataType switch
    {
        "Bool" => Random.Shared.Next(0, 2) == 1,
        "Int16" => (short)Random.Shared.Next(short.MinValue, short.MaxValue),
        "UInt16" => (ushort)Random.Shared.Next(ushort.MinValue, ushort.MaxValue + 1),
        "Int32" => Random.Shared.Next(-100_000, 100_000),
        "UInt32" => (uint)Random.Shared.NextInt64(0, (long)uint.MaxValue + 1),
        "Int64" => Random.Shared.NextInt64(-1_000_000, 1_000_000),
        "UInt64" => (ulong)Random.Shared.NextInt64(0, 1_000_000),
        "Float32" => (float)Math.Round(Random.Shared.NextDouble() * 100, 2),
        "Float64" => Math.Round(Random.Shared.NextDouble() * 1000, 4),
        "String" => $"simulated_{Random.Shared.Next(1000)}",
        "Hex" => (ushort)Random.Shared.Next(0, ushort.MaxValue + 1),
        "Binary" => Convert.ToString(Random.Shared.Next(0, 1 << 16), 2),
        _ => null
    };
}
