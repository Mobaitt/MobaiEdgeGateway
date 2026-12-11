using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Domain.DataPoints;

namespace EdgeGateway.Application.Abstractions.Collection;

/// <summary>Batch-oriented polling contract with explicit per-cycle outcomes.</summary>
public interface IPollingReader
{
    Task<CollectionResult> ReadBatchAsync(
        IReadOnlyList<DataPoint> dataPoints,
        CancellationToken cancellationToken = default);
}
