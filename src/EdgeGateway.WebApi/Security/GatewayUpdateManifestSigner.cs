// 业务说明：本 Web API 模块处理管理端身份认证、权限校验与凭据保护的 HTTP 边界，校验请求和访问权限后调用应用业务并返回稳定契约。
using System.Security.Cryptography;
using System.Text.Json;
using EdgeGateway.WebApi.Contracts.Gateway;

namespace EdgeGateway.WebApi.Security;
/// <summary>
/// 为网关更新清单生成和验证数字签名，确保更新来源可信且内容未被篡改。
/// </summary>

public static class GatewayUpdateManifestSigner
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// 对升级清单载荷进行数字签名，供网关代理验证发布内容。
    /// </summary>
    public static (string PayloadBase64, string SignatureBase64) Sign(
        GatewayUpdateManifestPayload payload,
        string privateKeyPem)
    {
        var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload, SerializerOptions);
        using var rsa = RSA.Create();
        rsa.ImportFromPem(privateKeyPem);
        var signature = rsa.SignData(payloadBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        return (Convert.ToBase64String(payloadBytes), Convert.ToBase64String(signature));
    }
}
