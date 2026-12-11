using EdgeGateway.DriverSdk.Models;

namespace EdgeGateway.DriverSdk;

/// <summary>Optional capability for writing a target value to a configured point.</summary>
public interface IDataPointWriter
{
    Task<DriverWriteResult> WriteAsync(
        DriverDataPoint dataPoint,
        object? targetValue,
        CancellationToken cancellationToken = default);
}
