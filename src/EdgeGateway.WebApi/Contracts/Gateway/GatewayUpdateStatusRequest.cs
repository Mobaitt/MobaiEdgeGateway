using System.ComponentModel.DataAnnotations;

namespace EdgeGateway.WebApi.Contracts.Gateway;

public sealed class GatewayUpdateStatusRequest
{
    [Required, StringLength(32)]
    [RegularExpression("^(Downloading|Verifying|Applying|Applied|RolledBack|Failed)$")]
    public string Status { get; set; } = string.Empty;

    [StringLength(500)]
    public string? Message { get; set; }
}
