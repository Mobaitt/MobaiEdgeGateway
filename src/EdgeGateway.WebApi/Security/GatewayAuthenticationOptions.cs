namespace EdgeGateway.WebApi.Security;

public sealed class GatewayAuthenticationOptions
{
    public List<GatewayUserOptions> Users { get; set; } = [];
    public string? HttpIngressApiKey { get; set; }
}

public sealed class GatewayUserOptions
{
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public List<string> Permissions { get; set; } = [];
}

public sealed record AuthenticatedGatewayUser(string Username, IReadOnlyList<string> Permissions);
