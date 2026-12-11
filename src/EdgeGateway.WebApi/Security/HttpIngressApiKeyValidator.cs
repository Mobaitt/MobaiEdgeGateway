using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace EdgeGateway.WebApi.Security;

public sealed class HttpIngressApiKeyValidator
{
    private readonly byte[] _configuredKey;

    public HttpIngressApiKeyValidator(IOptions<GatewayAuthenticationOptions> options)
    {
        _configuredKey = Encoding.UTF8.GetBytes(options.Value.HttpIngressApiKey ?? string.Empty);
        if (_configuredKey.Length is > 0 and < 32)
            throw new InvalidOperationException("Authentication:HttpIngressApiKey must contain at least 32 characters when configured.");
    }

    public bool IsValid(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate) || _configuredKey.Length < 32)
            return false;

        var candidateBytes = Encoding.UTF8.GetBytes(candidate);
        return candidateBytes.Length == _configuredKey.Length &&
               CryptographicOperations.FixedTimeEquals(candidateBytes, _configuredKey);
    }
}
