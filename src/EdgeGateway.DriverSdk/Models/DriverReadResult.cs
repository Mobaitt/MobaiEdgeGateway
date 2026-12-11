namespace EdgeGateway.DriverSdk.Models;

public sealed record DriverReadResult(
    IReadOnlyList<DriverPointValue> Values,
    int RequestedCount,
    bool ConnectionHealthy,
    TimeSpan Duration);
