// 业务说明：集中注册采集调度、数据处理、运行态存储和网关指标服务，供宿主组合运行时能力。
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Runtime.Collection;
using EdgeGateway.Runtime.Devices;
using Microsoft.Extensions.DependencyInjection;

namespace EdgeGateway.Runtime;
/// <summary>
/// 按应用层职责注册点位、设备、规则及发送等业务服务与依赖接口。
/// </summary>

public static class DependencyInjection
{
    /// <summary>
    /// 注册设备采集、数据处理和运行状态管理等后台服务。
    /// </summary>
    public static IServiceCollection AddGatewayRuntime(this IServiceCollection services)
    {
        services.AddSingleton<DeviceRuntimeStateStore>();
        services.AddSingleton<DataCollectionService>();
        services.AddSingleton<IDataCollectionRuntime>(provider => provider.GetRequiredService<DataCollectionService>());
        return services;
    }
}
