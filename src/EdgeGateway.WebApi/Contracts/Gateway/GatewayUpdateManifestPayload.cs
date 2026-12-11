// 业务说明：定义发布端签名覆盖的升级清单内容，代理据此验证目标网关、版本和不可变镜像摘要。
using System.Text.Json.Serialization;

namespace EdgeGateway.WebApi.Contracts.Gateway;

/// <summary>负责网关设备接入和运行管理相关能力，并保持网关内部接口和领域语义一致。 原有设计说明：Fixed-order JSON payload signed by the coordinator with RSA-PSS/SHA-256.</summary>
public sealed record GatewayUpdateManifestPayload(
    [property: JsonPropertyOrder(0), JsonPropertyName("schemaVersion")] string SchemaVersion,
    [property: JsonPropertyOrder(1), JsonPropertyName("keyId")] string KeyId,
    [property: JsonPropertyOrder(2), JsonPropertyName("gatewayId")] string GatewayId,
    [property: JsonPropertyOrder(3), JsonPropertyName("releaseId")] string ReleaseId,
    [property: JsonPropertyOrder(4), JsonPropertyName("version")] string Version,
    [property: JsonPropertyOrder(5), JsonPropertyName("imageReference")] string ImageReference,
    [property: JsonPropertyOrder(6), JsonPropertyName("digest")] string Digest,
    [property: JsonPropertyOrder(7), JsonPropertyName("issuedAtUtc")] DateTimeOffset IssuedAtUtc,
    [property: JsonPropertyOrder(8), JsonPropertyName("releaseNotes")] string ReleaseNotes);
