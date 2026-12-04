using EdgeGateway.Application;
using EdgeGateway.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace EdgeGateway.Host;

/// <summary>组合应用层与基础设施的注册，宿主不承担数据库或协议实现。</summary>
public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddEdgeGateway(this IServiceCollection services, string dbPath = "gateway.db")
    {
        services.AddGatewayApplication();
        services.AddGatewayInfrastructure(dbPath);
        return services;
    }
}
