using EdgeGateway.DriverSdk.Models;

namespace EdgeGateway.DriverSdk;

/// <summary>Creates independent protocol sessions from versioned, serialized connection settings.</summary>
public interface IDriverFactory
{
    string DriverId { get; }

    ValueTask<IDriverSession> CreateSessionAsync(
        DriverConnectionContext connection,
        CancellationToken cancellationToken = default);
}
