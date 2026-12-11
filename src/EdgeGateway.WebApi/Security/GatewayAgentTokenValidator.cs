using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using EdgeGateway.Application.Configuration;
using Microsoft.Extensions.Options;

namespace EdgeGateway.WebApi.Security;

public sealed class GatewayAgentTokenValidator(IOptions<GatewayManagementOptions> options)
{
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
