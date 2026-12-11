// 业务说明：校验远程升级代理只接受受信密钥签发、目标匹配且来源仓库获准的升级清单。
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace EdgeGateway.Tests;

/// <summary>
/// 验证网关升级清单的签名、设备目标和镜像来源边界，不运行 Docker 或部署脚本。
/// </summary>
public sealed class UpdaterManifestSecurityTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public void TrustedSignatureAndTargetAreRequiredBeforeManifestIsAccepted()
    {
        using var signingKey = RSA.Create(3072);
        var options = CreateOptions(signingKey.ExportRSAPublicKeyPem());
        var agent = new GatewayUpdateAgent(new HttpClient(), options);
        var manifest = CreateManifest();
        var signedEnvelope = Sign(manifest, signingKey);

        Assert.Equal(manifest, agent.VerifyAndValidate(signedEnvelope));

        var invalidSignature = signedEnvelope with { SignatureBase64 = Convert.ToBase64String(new byte[384]) };
        Assert.Throws<InvalidOperationException>(() => agent.VerifyAndValidate(invalidSignature));

        var wrongTarget = Sign(manifest with { GatewayId = "another-gateway" }, signingKey);
        Assert.Throws<InvalidOperationException>(() => agent.VerifyAndValidate(wrongTarget));

        var untrustedRegistry = Sign(
            manifest with
            {
                ImageReference = "untrusted.example.com/mobai/gateway@sha256:" + new string('b', 64),
                Digest = "sha256:" + new string('b', 64)
            },
            signingKey);
        Assert.Throws<InvalidOperationException>(() => agent.VerifyAndValidate(untrustedRegistry));
    }

    private static UpdaterOptions CreateOptions(string publicKey) => new()
    {
        CoordinatorUrl = new Uri("https://coordinator.example/api/updates"),
        GatewayId = "gateway-01",
        AgentToken = new string('t', 40),
        SigningPublicKeys = new Dictionary<string, string>(StringComparer.Ordinal) { ["test-key"] = publicKey },
        AllowedRegistries = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "registry.example.com" },
        DeploymentScriptPath = Path.Combine(Path.GetTempPath(), "unused-deployment-script")
    };

    private static GatewayUpdateManifestPayload CreateManifest() => new(
        "1",
        "test-key",
        "gateway-01",
        "0123456789abcdef0123456789abcdef",
        "1.2.3",
        "registry.example.com/mobai/gateway@sha256:" + new string('a', 64),
        "sha256:" + new string('a', 64),
        DateTimeOffset.UtcNow,
        "test release");

    private static GatewayUpdateEnvelope Sign(GatewayUpdateManifestPayload manifest, RSA signingKey)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
        var signature = signingKey.SignData(payload, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        return new GatewayUpdateEnvelope(
            manifest.ReleaseId,
            Convert.ToBase64String(payload),
            Convert.ToBase64String(signature),
            "Pending");
    }
}
