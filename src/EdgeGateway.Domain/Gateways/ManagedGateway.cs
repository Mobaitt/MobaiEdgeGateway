// 业务说明：描述中心登记的边缘网关身份、最近心跳和资源统计，用于集群列表展示在线状态与设备规模。
namespace EdgeGateway.Domain.Gateways;

/// <summary>记录一个由中心管理的边缘网关及其心跳时间、版本和设备/通道/点位数量。</summary>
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
