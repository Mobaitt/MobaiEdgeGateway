namespace EdgeGateway.WebApi.Contracts.Gateway;

public sealed record GatewayUpdateEnvelope(string ReleaseId, string SignedPayloadBase64, string SignatureBase64, string Status);
