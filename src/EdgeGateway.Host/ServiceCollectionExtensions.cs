// 业务说明：本宿主模块组合应用服务、基础设施和运行时，按托管生命周期启动及停止网关后台任务。
using EdgeGateway.Application;
using EdgeGateway.Infrastructure;
using EdgeGateway.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;

namespace EdgeGateway.Host;

/// <summary>组合应用层与基础设施的注册，宿主不承担数据库或协议实现。</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// 注册网关宿主所需的应用用例、协议适配、数据库和运行时服务。
    /// </summary>
    public static IServiceCollection AddEdgeGateway(
        this IServiceCollection services,
        string dbPath = "gateway.db",
        IConfiguration? configuration = null,
        string? databaseConnectionString = null)
    {
        services.AddGatewayApplication();
        services.AddGatewayInfrastructure(dbPath, configuration, databaseConnectionString);
        services.AddGatewayRuntime();
        return services;
    }
}
