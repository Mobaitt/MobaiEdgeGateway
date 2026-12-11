namespace EdgeGateway.DriverSdk.Models;

/// <summary>Protocol-neutral connection input; protocol-specific settings stay in versioned JSON.</summary>
public sealed record DriverConnectionContext(
    string InstanceId,
    string Address,
    int? Port,
    int ConfigurationVersion,
    string ConfigurationJson,
    TimeSpan? Timeout);
