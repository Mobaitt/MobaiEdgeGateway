// 业务说明：本宿主模块组合应用服务、基础设施和运行时，按托管生命周期启动及停止网关后台任务。
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using EdgeGateway.Application.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// 纯控制台宿主入口
/// 不依赖 ASP.NET Core，适用于无需 Web API 的纯采集场景
/// 如需 Web API，请改用 EdgeGateway.WebApi 项目启动
/// </summary>
namespace EdgeGateway.Host.Hosting;
/// <summary>
/// 解析控制台启动参数并进入网关宿主启动流程。
/// </summary>

public static class ConsoleEntryPoint
{
    /// <summary>
    /// 解析宿主启动参数并启动网关后台服务，协调退出信号和资源清理。
    /// </summary>
    public static async Task RunAsync(string[] args)
    {
        var host = Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder(args)
            .ConfigureServices((context, services) =>
            {
                var configuredTimeout = context.Configuration["GatewayOptions:Shutdown:TotalTimeoutSeconds"];
                var shutdownTimeoutSeconds = int.TryParse(configuredTimeout, out var parsedTimeout)
                    ? Math.Clamp(parsedTimeout, 1, 3600)
                    : 120;
                services.Configure<HostOptions>(options =>
                    options.ShutdownTimeout = TimeSpan.FromSeconds(shutdownTimeoutSeconds + 15));
                services.Configure<GatewayOptions>(context.Configuration.GetSection("GatewayOptions"));
                services.AddEdgeGateway(dbPath: "gateway.db", configuration: context.Configuration);
                services.AddHostedService<GatewayWorker>();
            })
            .ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                logging.AddConsole();
                logging.SetMinimumLevel(LogLevel.Debug);
            })
            .Build();

        await host.Services.InitializeDatabaseAsync();
        await host.RunAsync();
    }
}
