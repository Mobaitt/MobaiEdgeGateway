// 业务说明：本 Web API 模块处理管理端身份认证、权限校验与凭据保护的 HTTP 边界，校验请求和访问权限后调用应用业务并返回稳定契约。
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace EdgeGateway.WebApi.Security;
/// <summary>
/// 验证外部 HTTP 数据入口使用的 API 密钥，阻止未授权数据写入。
/// </summary>

public sealed class HttpIngressApiKeyValidator
{
    private readonly byte[][] _configuredKeys;

    public HttpIngressApiKeyValidator(IOptions<GatewayAuthenticationOptions> options)
    {
        var configuredKeys = (options.Value.HttpIngressApiKeys ?? [])
            .Append(options.Value.HttpIngressApiKey ?? string.Empty)
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (configuredKeys.Any(key => Encoding.UTF8.GetByteCount(key) < 32))
            throw new InvalidOperationException("Authentication:HttpIngressApiKey(s) must contain at least 32 UTF-8 bytes when configured.");
        _configuredKeys = configuredKeys.Select(Encoding.UTF8.GetBytes).ToArray();
    }

    /// <summary>
    /// 校验 HTTP 数据上报请求携带的共享 API 密钥。
    /// </summary>
    public bool IsValid(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate) || _configuredKeys.Length == 0)
            return false;

        var candidateBytes = Encoding.UTF8.GetBytes(candidate);
        var matched = false;
        foreach (var key in _configuredKeys)
        {
            var sameLength = candidateBytes.Length == key.Length;
            var comparison = new byte[Math.Max(candidateBytes.Length, key.Length)];
            candidateBytes.CopyTo(comparison, 0);
            var expected = new byte[comparison.Length];
            key.CopyTo(expected, 0);
            var fixedTimeEqual = CryptographicOperations.FixedTimeEquals(comparison, expected);
            matched |= sameLength & fixedTimeEqual;
        }
        return matched;
    }
}
