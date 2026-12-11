namespace EdgeGateway.DriverSdk;

/// <summary>
/// Stable, protocol-neutral metadata for a driver implementation.
/// This contract intentionally has no dependency on application, domain, runtime, or infrastructure assemblies.
/// </summary>
public sealed record DriverDefinition(
    string Id,
    string Name,
    string ProtocolId,
    DriverCapabilities Capabilities,
    int ConfigurationVersion,
    string ConfigurationSchema);
