// 业务说明：本 Web API 模块处理管理端身份认证、权限校验与凭据保护的 HTTP 边界，校验请求和访问权限后调用应用业务并返回稳定契约。
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using EdgeGateway.Application.Configuration;
using Microsoft.Extensions.Options;

namespace EdgeGateway.WebApi.Security;
/// <summary>
/// 验证边缘网关代理访问管理控制面的身份令牌。
/// </summary>

public sealed class GatewayAgentTokenValidator(IOptions<GatewayManagementOptions> options)
{
    /// <summary>
    /// 校验升级代理访问控制面时使用的网关身份令牌。
    /// </summary>
    public bool IsValid(string gatewayId, string? authorizationHeader)
    {
        var configuredTokens = options.Value.AgentTokens;
        if (configuredTokens is null || !configuredTokens.TryGetValue(gatewayId, out var expectedToken) ||
            string.IsNullOrWhiteSpace(expectedToken) ||
            !AuthenticationHeaderValue.TryParse(authorizationHeader, out var header) ||
            !string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(header.Parameter))
            return false;

        var expected = Encoding.UTF8.GetBytes(expectedToken);
        var provided = Encoding.UTF8.GetBytes(header.Parameter);
        return expected.Length >= 32 && expected.Length == provided.Length &&
               CryptographicOperations.FixedTimeEquals(expected, provided);
    }
}
