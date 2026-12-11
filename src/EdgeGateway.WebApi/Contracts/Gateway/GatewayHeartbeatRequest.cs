using System.ComponentModel.DataAnnotations;

namespace EdgeGateway.WebApi.Contracts.Gateway;

public sealed class GatewayHeartbeatRequest
{
    [Required, StringLength(128, MinimumLength = 1)]
    public string GatewayId { get; set; } = string.Empty;

    [Required, StringLength(128, MinimumLength = 1)]
    public string Name { get; set; } = string.Empty;

    [Required, StringLength(64, MinimumLength = 1)]
    public string Version { get; set; } = string.Empty;

    [Range(0, int.MaxValue)] public int TotalDevices { get; set; }
    [Range(0, int.MaxValue)] public int EnabledDevices { get; set; }
    [Range(0, int.MaxValue)] public int TotalChannels { get; set; }
    [Range(0, int.MaxValue)] public int EnabledChannels { get; set; }
    [Range(0, int.MaxValue)] public int TotalDataPoints { get; set; }
}
