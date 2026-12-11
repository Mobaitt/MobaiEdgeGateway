// 业务说明：本契约模块声明设备采集、数据处理与实时快照所依赖的接口边界，使应用业务不直接依赖具体协议或存储实现。
using System.Diagnostics;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Domain.DataPoints;

namespace EdgeGateway.Application.Abstractions.Collection;

/// <summary>负责设备数据采集、处理和快照相关能力，并保持网关内部接口和领域语义一致。 原有设计说明：Routes reads through the batch contract while preserving legacy strategies during migration.</summary>
public static class CollectionStrategyReadExtensions
{
    /// <summary>
    /// 兼容批量与单点读取驱动，将读取结果统一为批量采集响应。
    /// </summary>
    public static Task<CollectionResult> ReadBatchCompatibleAsync(
        this ICollectionStrategy strategy,
        IReadOnlyList<DataPoint> dataPoints,
        CancellationToken cancellationToken = default)
    {
        if (strategy is IPollingReader pollingReader)
            return pollingReader.ReadBatchAsync(dataPoints, cancellationToken);

        return ReadLegacyBatchAsync(strategy, dataPoints, cancellationToken);
    }

    private static async Task<CollectionResult> ReadLegacyBatchAsync(
        ICollectionStrategy strategy,
        IReadOnlyList<DataPoint> dataPoints,
        CancellationToken cancellationToken)
    {
        var startedAt = Stopwatch.GetTimestamp();
        var values = new List<CollectedData>(dataPoints.Count);
        await strategy.ReadAsync(dataPoints, data =>
        {
            values.Add(data);
            return Task.CompletedTask;
        }, cancellationToken);

        return CollectionResult.Create(
            values,
            dataPoints.Count,
            strategy.IsConnected,
            Stopwatch.GetElapsedTime(startedAt));
    }
}
