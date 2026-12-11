namespace EdgeGateway.Domain.Gateways;

/// <summary>The latest update assignment and report state for one managed gateway.</summary>
public sealed class GatewayUpdateAssignment
{
    public string GatewayId { get; set; } = string.Empty;
    public string ReleaseId { get; set; } = string.Empty;
    public string SignedPayloadBase64 { get; set; } = string.Empty;
    public string SignatureBase64 { get; set; } = string.Empty;
    public string Status { get; set; } = "Pending";
    public string? StatusMessage { get; set; }
    public DateTime UpdatedAt { get; set; }
    public GatewayUpdateRelease Release { get; set; } = null!;
}
