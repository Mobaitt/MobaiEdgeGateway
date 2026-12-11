using EdgeGateway.WebApi.Configuration;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EdgeGateway.Tests;

public class CorsPolicyTests
{
    [Fact]
    public async Task ConfiguredCorsPolicyAllowsOnlyExplicitOrigins()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Cors:AllowedOrigins:0"] = "https://console.example.local",
                ["Cors:AllowedOrigins:1"] = "http://localhost:3000"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddConfiguredCors(configuration);
        using var provider = services.BuildServiceProvider();
        var corsProvider = provider.GetRequiredService<ICorsPolicyProvider>();

        var policy = await corsProvider.GetPolicyAsync(new DefaultHttpContext(), CorsRegistration.PolicyName);

        Assert.NotNull(policy);
        Assert.Contains("https://console.example.local", policy!.Origins);
        Assert.Contains("http://localhost:3000", policy.Origins);
        Assert.DoesNotContain("https://untrusted.example", policy.Origins);
        Assert.DoesNotContain("*", policy.Origins);
    }

    [Fact]
    public async Task CorsPolicyHasNoCrossOriginAllowListByDefault()
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddConfiguredCors(configuration);
        using var provider = services.BuildServiceProvider();

        var policy = await provider.GetRequiredService<ICorsPolicyProvider>()
            .GetPolicyAsync(new DefaultHttpContext(), CorsRegistration.PolicyName);

        Assert.NotNull(policy);
        Assert.Empty(policy!.Origins);
    }
}
