// 业务说明：描述签名且不可变的网关镜像发布版本，固定版本摘要、发布说明和目标网关分配。
namespace EdgeGateway.Domain.Gateways;

/// <summary>表示可分配给一个或多个网关的不可变发布版本，镜像摘要和签名内容在发布后保持一致。</summary>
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
