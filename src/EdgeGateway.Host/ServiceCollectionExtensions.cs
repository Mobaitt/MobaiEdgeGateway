using EdgeGateway.Application;
using EdgeGateway.Infrastructure;
using EdgeGateway.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;

namespace EdgeGateway.Host;

/// <summary>组合应用层与基础设施的注册，宿主不承担数据库或协议实现。</summary>
public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddEdgeGateway(
        this IServiceCollection services,
        string dbPath = "gateway.db",
        IConfiguration? configuration = null)
    {
        services.AddGatewayApplication();
        services.AddGatewayInfrastructure(dbPath, configuration);
        services.AddGatewayRuntime();
        return services;
    }
}
