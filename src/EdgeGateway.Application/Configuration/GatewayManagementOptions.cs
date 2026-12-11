namespace EdgeGateway.Application.Configuration;

/// <summary>Optional outbound heartbeat and inbound agent authentication for a fleet coordinator.</summary>
public sealed class GatewayManagementOptions
{
    /// <summary>Full HTTPS endpoint of the coordinator heartbeat API. Empty disables outbound heartbeats.</summary>
    public string CoordinatorHeartbeatUrl { get; set; } = string.Empty;

    /// <summary>Per-gateway bearer token used by this instance when it reports to a coordinator.</summary>
    public string AgentToken { get; set; } = string.Empty;

    /// <summary>Coordinator-side map from gateway ID to its dedicated bearer token.</summary>
    public Dictionary<string, string> AgentTokens { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Key ID included in signed remote update manifests.</summary>
    public string ReleaseSigningKeyId { get; set; } = "primary";

    /// <summary>Coordinator-only PEM private key used to sign remote update manifests.</summary>
    public string ReleaseSigningPrivateKeyPem { get; set; } = string.Empty;

    public int HeartbeatIntervalSeconds { get; set; } = 30;
    public int OfflineThresholdSeconds { get; set; } = 90;
}
