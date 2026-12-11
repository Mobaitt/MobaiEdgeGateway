using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Runtime.Collection;
using EdgeGateway.Runtime.Devices;
using Microsoft.Extensions.DependencyInjection;

namespace EdgeGateway.Runtime;

public static class DependencyInjection
{
    public static IServiceCollection AddGatewayRuntime(this IServiceCollection services)
    {
        services.AddSingleton<DeviceRuntimeStateStore>();
        services.AddSingleton<DataCollectionService>();
        services.AddSingleton<IDataCollectionRuntime>(provider => provider.GetRequiredService<DataCollectionService>());
        return services;
    }
}
