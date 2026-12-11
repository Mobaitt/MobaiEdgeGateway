using EdgeGateway.DriverSdk.Models;

namespace EdgeGateway.DriverSdk;

/// <summary>Optional capability for drivers that receive data asynchronously from a subscription.</summary>
public interface ISubscriptionReader
{
    IAsyncEnumerable<DriverPointValue> ReadUpdatesAsync(
        IReadOnlyList<DriverDataPoint> dataPoints,
        CancellationToken cancellationToken = default);
}
