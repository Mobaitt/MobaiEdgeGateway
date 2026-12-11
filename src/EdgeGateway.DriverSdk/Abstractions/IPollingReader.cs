using EdgeGateway.DriverSdk.Models;

namespace EdgeGateway.DriverSdk;

/// <summary>Optional capability for drivers that read a batch of configured points on demand.</summary>
public interface IPollingReader
{
    Task<DriverReadResult> ReadAsync(
        IReadOnlyList<DriverDataPoint> dataPoints,
        CancellationToken cancellationToken = default);
}
