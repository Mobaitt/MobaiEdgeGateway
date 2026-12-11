// 业务说明：集中注册设备、点位、规则和通道用例及其配置校验，确保 API 与后台运行时复用同一业务服务。
using EdgeGateway.Application.DataPoints;
using EdgeGateway.Application.DataPoints.Templates;
using EdgeGateway.Application.Devices;
using EdgeGateway.Application.Rules;
using EdgeGateway.Application.Sending;
using Microsoft.Extensions.DependencyInjection;

namespace EdgeGateway.Application;
/// <summary>
/// 按应用层职责注册点位、设备、规则及发送等业务服务与依赖接口。
/// </summary>

public static class DependencyInjection
{
    /// <summary>
    /// 注册应用层用例服务及其依赖的抽象接口实现。
    /// </summary>
    public static IServiceCollection AddGatewayApplication(this IServiceCollection services)
    {
        services.AddScoped<DeviceManagementService>();
        services.AddScoped<DataPointTemplateService>();
        services.AddScoped<DataPointControlService>();
        services.AddScoped<DataPointDiagnosticService>();
        services.AddScoped<RuleManagementService>();
        services.AddSingleton<DataSendService>();
        return services;
    }
}
