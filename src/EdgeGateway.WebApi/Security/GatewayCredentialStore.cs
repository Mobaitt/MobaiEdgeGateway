using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace EdgeGateway.WebApi.Security;

public sealed class GatewayCredentialStore
{
    private sealed record StoredCredential(string PasswordHash, IReadOnlyList<string> Permissions);

    private readonly Dictionary<string, StoredCredential> _users;
    private readonly IPasswordHasher<string> _passwordHasher;

    public GatewayCredentialStore(
        IOptions<GatewayAuthenticationOptions> options,
        IPasswordHasher<string> passwordHasher)
    {
        _passwordHasher = passwordHasher;
        _users = new Dictionary<string, StoredCredential>(StringComparer.OrdinalIgnoreCase);

        foreach (var configuredUser in options.Value.Users ?? [])
        {
            if (configuredUser == null)
                throw new InvalidOperationException("Authentication:Users contains an empty entry.");

            if (string.IsNullOrWhiteSpace(configuredUser.Username))
                throw new InvalidOperationException("Authentication user names must contain between 1 and 64 characters.");
            var username = configuredUser.Username.Trim();
            if (username.Length is < 1 or > 64)
                throw new InvalidOperationException("Authentication user names must contain between 1 and 64 characters.");
            if (configuredUser.Password == null || configuredUser.Password.Length < 14)
                throw new InvalidOperationException($"The configured password for '{username}' must contain at least 14 characters.");

            var permissions = (configuredUser.Permissions ?? [])
                .Select(permission => permission.Trim())
                .Where(permission => permission.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            var unknownPermission = permissions.FirstOrDefault(permission => !GatewayPermissions.All.Contains(permission));
            if (unknownPermission != null)
                throw new InvalidOperationException($"Unknown permission '{unknownPermission}' is configured for user '{username}'.");

            if (!_users.TryAdd(username, new StoredCredential(
                    _passwordHasher.HashPassword(username, configuredUser.Password),
                    permissions)))
            {
                throw new InvalidOperationException($"Authentication user '{username}' is configured more than once.");
            }
        }
    }

    public bool TryAuthenticate(string username, string password, out AuthenticatedGatewayUser? user)
    {
        user = null;
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password) || password.Length > 256 ||
            !_users.TryGetValue(username.Trim(), out var credential))
            return false;

        var result = _passwordHasher.VerifyHashedPassword(username.Trim(), credential.PasswordHash, password);
        if (result == PasswordVerificationResult.Failed)
            return false;

        user = new AuthenticatedGatewayUser(username.Trim(), credential.Permissions);
        return true;
    }
}
