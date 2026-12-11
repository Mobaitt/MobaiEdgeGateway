using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Domain.DataPoints;

namespace EdgeGateway.Application.Abstractions.Collection;

/// <summary>Receives pushed values from a connected device instead of polling it.</summary>
public interface ISubscriptionReader
{
    /// <summary>
    /// Waits for the next batch of updates. Returns an empty, healthy batch after
    /// <paramref name="idleTimeout"/> so the runtime can refresh point configuration;
    /// an idle batch is not a point read failure.
    /// </summary>
    Task<CollectionResult> ReadUpdatesAsync(
        IReadOnlyList<DataPoint> dataPoints,
        TimeSpan idleTimeout,
        CancellationToken cancellationToken = default);
}
