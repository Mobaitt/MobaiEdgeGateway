using EdgeGateway.WebApi.Security;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace EdgeGateway.Tests.Unit;

public sealed class GatewayAuthenticationTests
{
    [Fact]
    public void CredentialStore_HashesAndValidatesConfiguredPasswords()
    {
        var store = CreateCredentialStore();

        Assert.True(store.TryAuthenticate("operator", "correct horse battery staple", out var user));
        Assert.NotNull(user);
        Assert.Equal("operator", user.Username);
        Assert.Contains(GatewayPermissions.DataPointRead, user.Permissions);
        Assert.False(store.TryAuthenticate("operator", "wrong password", out _));
        Assert.False(store.TryAuthenticate("unknown", "correct horse battery staple", out _));
    }

    [Fact]
    public void CredentialStore_RejectsWeakPasswordsAndUnknownPermissions()
    {
        var hasher = new PasswordHasher<string>();

        Assert.Throws<InvalidOperationException>(() => new GatewayCredentialStore(
            Options.Create(new GatewayAuthenticationOptions
            {
                Users = [new GatewayUserOptions { Username = "operator", Password = "short", Permissions = [] }]
            }),
            hasher));

        Assert.Throws<InvalidOperationException>(() => new GatewayCredentialStore(
            Options.Create(new GatewayAuthenticationOptions
            {
                Users = [new GatewayUserOptions
                {
                    Username = "operator",
                    Password = "correct horse battery staple",
                    Permissions = ["datapoint:unknown"]
                }]
            }),
            hasher));
    }

    [Fact]
    public void HttpIngressValidator_RequiresConfiguredLongKeyAndExactMatch()
    {
        var configuredKey = new string('k', 32);
        var validator = new HttpIngressApiKeyValidator(Options.Create(new GatewayAuthenticationOptions
        {
            HttpIngressApiKey = configuredKey
        }));

        Assert.True(validator.IsValid(configuredKey));
        Assert.False(validator.IsValid(configuredKey + "x"));
        Assert.False(validator.IsValid(null));

        Assert.Throws<InvalidOperationException>(() => new HttpIngressApiKeyValidator(
            Options.Create(new GatewayAuthenticationOptions { HttpIngressApiKey = "short" })));
    }

    [Fact]
    public async Task AuthorizationPolicies_DenyAnonymousAndHonorPermissionClaims()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddGatewayAuthentication(new ConfigurationBuilder().Build(), new TestHostEnvironment());
        await using var provider = services.BuildServiceProvider();
        var authorization = provider.GetRequiredService<IAuthorizationService>();
        var policyProvider = provider.GetRequiredService<IAuthorizationPolicyProvider>();

        var fallback = await policyProvider.GetFallbackPolicyAsync();
        Assert.NotNull(fallback);
        Assert.Contains(fallback.Requirements, requirement => requirement is DenyAnonymousAuthorizationRequirement);

        var anonymous = new ClaimsPrincipal(new ClaimsIdentity());
        var authenticatedNoPermissions = CreatePrincipal("reader");
        var pointReader = CreatePrincipal("reader", GatewayPermissions.DataPointRead);
        var administrator = CreatePrincipal("admin", GatewayPermissions.SystemAdmin);

        Assert.False((await authorization.AuthorizeAsync(anonymous, GatewayPermissions.DeviceRead)).Succeeded);
        Assert.False((await authorization.AuthorizeAsync(authenticatedNoPermissions, GatewayPermissions.DeviceRead)).Succeeded);
        Assert.True((await authorization.AuthorizeAsync(pointReader, GatewayPermissions.DataPointRead)).Succeeded);
        Assert.False((await authorization.AuthorizeAsync(pointReader, GatewayPermissions.DataPointWrite)).Succeeded);
        Assert.True((await authorization.AuthorizeAsync(administrator, GatewayPermissions.DataPointWrite)).Succeeded);
    }

    private static GatewayCredentialStore CreateCredentialStore() => new(
        Options.Create(new GatewayAuthenticationOptions
        {
            Users =
            [
                new GatewayUserOptions
                {
                    Username = "operator",
                    Password = "correct horse battery staple",
                    Permissions = [GatewayPermissions.DataPointRead]
                }
            ]
        }),
        new PasswordHasher<string>());

    private static ClaimsPrincipal CreatePrincipal(string username, params string[] permissions)
    {
        var claims = new List<Claim> { new(ClaimTypes.Name, username) };
        claims.AddRange(permissions.Select(permission => new Claim(GatewayPermissions.PermissionClaim, permission)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "EdgeGateway.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
