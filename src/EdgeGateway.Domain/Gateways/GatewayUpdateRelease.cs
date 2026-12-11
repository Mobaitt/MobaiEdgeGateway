namespace EdgeGateway.Domain.Gateways;

/// <summary>A signed, immutable container release assigned to one or more gateways.</summary>
public sealed class GatewayUpdateRelease
{
    public string ReleaseId { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string ImageReference { get; set; } = string.Empty;
    public string Digest { get; set; } = string.Empty;
    public string ReleaseNotes { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public ICollection<GatewayUpdateAssignment> Assignments { get; set; } = new List<GatewayUpdateAssignment>();
}
