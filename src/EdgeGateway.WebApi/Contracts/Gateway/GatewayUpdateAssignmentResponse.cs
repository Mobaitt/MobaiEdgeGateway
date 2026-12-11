namespace EdgeGateway.WebApi.Contracts.Gateway;

public sealed record GatewayUpdateAssignmentResponse(
    string GatewayId,
    string ReleaseId,
    string Version,
    string ImageReference,
    string Status,
    string? StatusMessage,
    DateTime UpdatedAt);
