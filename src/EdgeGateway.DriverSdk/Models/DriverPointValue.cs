namespace EdgeGateway.DriverSdk.Models;

public sealed record DriverPointValue(
    string PointId,
    object? Value,
    DriverDataQuality Quality,
    DateTimeOffset Timestamp,
    string? ErrorMessage = null,
    object? RawValue = null,
    IReadOnlyList<ushort>? RawRegisters = null);
