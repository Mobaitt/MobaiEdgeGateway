// 业务说明：记录单台网关接收的升级发布分配、签名载荷及代理执行状态，供任务领取和结果追踪使用。
namespace EdgeGateway.Domain.Gateways;

/// <summary>表示一个发布版本分配给单台网关后的执行记录，保存代理领取的签名载荷和最新回报状态。</summary>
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
