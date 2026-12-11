namespace EdgeGateway.WebApi.Contracts.Gateway;

public sealed record ManagedGatewayResponse(
    string GatewayId,
    string Name,
    string Version,
    DateTime LastHeartbeatAt,
    bool IsOnline,
    int TotalDevices,
    int EnabledDevices,
    int TotalChannels,
    int EnabledChannels,
    int TotalDataPoints);
