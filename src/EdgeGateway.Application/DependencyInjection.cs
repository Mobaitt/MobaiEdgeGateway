using EdgeGateway.Application.DataPoints;
using EdgeGateway.Application.DataPoints.Templates;
using EdgeGateway.Application.Devices;
using EdgeGateway.Application.Rules;
using EdgeGateway.Application.Sending;
using Microsoft.Extensions.DependencyInjection;

namespace EdgeGateway.Application;

public static class DependencyInjection
{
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
