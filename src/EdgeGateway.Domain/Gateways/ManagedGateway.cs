namespace EdgeGateway.Domain.Gateways;

/// <summary>A gateway reported to this instance acting as the fleet coordinator.</summary>
public sealed class ManagedGateway
{
    public string GatewayId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public DateTime LastHeartbeatAt { get; set; }
    public int TotalDevices { get; set; }
    public int EnabledDevices { get; set; }
    public int TotalChannels { get; set; }
    public int EnabledChannels { get; set; }
    public int TotalDataPoints { get; set; }
}
