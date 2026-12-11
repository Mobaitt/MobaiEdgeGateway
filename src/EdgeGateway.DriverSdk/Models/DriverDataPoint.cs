namespace EdgeGateway.DriverSdk.Models;

/// <summary>Immutable point description passed across the driver SDK boundary.</summary>
public sealed record DriverDataPoint(
    string Id,
    string Tag,
    string Name,
    string Address,
    string DataType,
    string? Unit,
    string ConfigurationJson);
