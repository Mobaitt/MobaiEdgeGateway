using System.Security.Cryptography;
using System.Text.Json;
using EdgeGateway.WebApi.Contracts.Gateway;

namespace EdgeGateway.WebApi.Security;

public static class GatewayUpdateManifestSigner
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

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
