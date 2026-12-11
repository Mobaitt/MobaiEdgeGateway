// 业务说明：定义当前网关运行状态和设备、通道、点位统计的管理端响应格式。
namespace EdgeGateway.WebApi.Contracts.Gateway;

/// <summary>网关整体运行状态响应</summary>
public class GatewayStatusResponse
{
    /// <summary>本地网关实例 ID。</summary>
    public string GatewayId { get; set; } = "edge-gateway-001";

    /// <summary>本地网关展示名称。</summary>
    public string GatewayName { get; set; } = "Mobai Edge Gateway";

    /// <summary>网关服务是否正在运行（能访问到此接口即为运行中）</summary>
    public bool IsRunning { get; set; }

    /// <summary>总设备数</summary>
    public int TotalDevices { get; set; }

    /// <summary>已启用设备数</summary>
    public int EnabledDevices { get; set; }

    /// <summary>总发送通道数</summary>
    public int TotalChannels { get; set; }

    /// <summary>已启用通道数</summary>
    public int EnabledChannels { get; set; }

    /// <summary>总数据点数量</summary>
    public int TotalDataPoints { get; set; }

    /// <summary>服务器当前时间（UTC）</summary>
    public DateTime ServerTime { get; set; } = DateTime.UtcNow;

    /// <summary>网关版本号</summary>
    public string Version { get; set; } = "1.0.0";
}
