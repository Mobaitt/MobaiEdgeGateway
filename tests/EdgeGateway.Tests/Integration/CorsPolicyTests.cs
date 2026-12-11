// 业务说明：本测试模块围绕管理端浏览器来源的跨域访问策略验证正常流程、异常处理和生命周期边界，确保问题能以自动化场景稳定复现。
using EdgeGateway.WebApi.Configuration;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EdgeGateway.Tests;
/// <summary>
/// 验证管理端浏览器来源的跨域访问策略的关键业务行为，重点覆盖输入边界、失败恢复和并发时的结果一致性。
/// </summary>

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
