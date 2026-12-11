using System.Diagnostics;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Domain.DataPoints;

namespace EdgeGateway.Application.Abstractions.Collection;

/// <summary>Routes reads through the batch contract while preserving legacy strategies during migration.</summary>
public static class CollectionStrategyReadExtensions
{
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
