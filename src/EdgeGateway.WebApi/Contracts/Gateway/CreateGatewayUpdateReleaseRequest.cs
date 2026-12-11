using System.ComponentModel.DataAnnotations;

namespace EdgeGateway.WebApi.Contracts.Gateway;

public sealed class CreateGatewayUpdateReleaseRequest
{
    [Required, StringLength(64, MinimumLength = 1)]
    [RegularExpression("^[A-Za-z0-9][A-Za-z0-9.+_-]{0,63}$")]
    public string Version { get; set; } = string.Empty;

    [Required, StringLength(512, MinimumLength = 1)]
    [RegularExpression("^[a-z0-9][a-z0-9.:/_-]*@sha256:[a-f0-9]{64}$")]
    public string ImageReference { get; set; } = string.Empty;

    [StringLength(1000)]
    public string? ReleaseNotes { get; set; }

    [Required, MinLength(1), MaxLength(100)]
    public List<string> GatewayIds { get; set; } = [];
}
