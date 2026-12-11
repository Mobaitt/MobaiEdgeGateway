// 业务说明：定义边缘网关向中心上报身份、版本、心跳时间和设备通道容量的请求字段。
using System.ComponentModel.DataAnnotations;

namespace EdgeGateway.WebApi.Contracts.Gateway;
/// <summary>
/// 定义网关设备接入、运行管理与数据服务操作的请求数据契约，承载业务所需输入并作为接口校验边界。
/// </summary>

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
