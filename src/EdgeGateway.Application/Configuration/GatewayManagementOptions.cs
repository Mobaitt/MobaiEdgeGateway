// 业务说明：集中配置中心协调服务地址、单网关身份令牌、发布签名密钥和心跳离线判定周期。
namespace EdgeGateway.Application.Configuration;

/// <summary>声明网关向协调中心上报心跳、验证代理身份和签发升级清单所需的运行配置。</summary>
public sealed class GatewayManagementOptions
{
    /// <summary>协调中心心跳接口的 HTTPS 地址；留空时不主动上报。</summary>
    public string CoordinatorHeartbeatUrl { get; set; } = string.Empty;

    /// <summary>当前边缘网关上报心跳时使用的专属 Bearer Token。</summary>
    public string AgentToken { get; set; } = string.Empty;

    /// <summary>中心节点按 GatewayId 保存的独立令牌映射，避免不同网关共享上报凭据。</summary>
    public Dictionary<string, string> AgentTokens { get; set; } = new(StringComparer.Ordinal);

    /// <summary>升级清单中标识发布公钥的 KeyId，代理据此选择可信公钥验签。</summary>
    public string ReleaseSigningKeyId { get; set; } = "primary";

    /// <summary>仅中心发布端使用的 PEM 私钥，用于签署升级清单；必须通过密钥管理服务提供。</summary>
    public string ReleaseSigningPrivateKeyPem { get; set; } = string.Empty;

    /// <summary>边缘网关主动上报心跳的间隔。</summary>
    public int HeartbeatIntervalSeconds { get; set; } = 30;
    /// <summary>中心端超过该时长未收到心跳后，将网关标记为离线。</summary>
    public int OfflineThresholdSeconds { get; set; } = 90;
}
