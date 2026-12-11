namespace EdgeGateway.DriverSdk.Models;

/// <summary>Separates protocol acknowledgement from an optional value read back from the device.</summary>
public sealed record DriverWriteResult(
    bool ProtocolAcknowledged,
    object? ReadbackValue,
    string? ErrorMessage = null);
