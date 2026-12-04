using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Abstractions.Rules;
using EdgeGateway.Application.Abstractions.Sending;
using EdgeGateway.Application.Configuration;
using EdgeGateway.Domain.Channels;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Rules;
using EdgeGateway.Infrastructure.Communication;
using EdgeGateway.Infrastructure.Communication.Http;
using EdgeGateway.Infrastructure.Communication.LocalFile;
using EdgeGateway.Infrastructure.Communication.Modbus;
using EdgeGateway.Infrastructure.Communication.Mqtt;
using EdgeGateway.Infrastructure.Communication.Simulator;
using EdgeGateway.Infrastructure.Communication.WebSocket;
using EdgeGateway.Infrastructure.Persistence.Repositories;
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EdgeGateway.Infrastructure;

/// <summary>
/// 依赖注入注册扩展类。
/// </summary>
public static class DependencyInjection
{
    /// <summary>
    /// 注册边缘网关所需服务。
    /// </summary>
    public static IServiceCollection AddGatewayInfrastructure(
        this IServiceCollection services,
        string dbPath = "gateway.db")
    {
        services.Configure<GatewayOptions>(options => options.Database.ConnectionString = $"Data Source={dbPath}");
        // Factory 同时注册可供请求作用域使用的 DbContext，避免重复注册两套 options。
        services.AddDbContextFactory<GatewayDbContext>((provider, options) =>
        {
            options.UseSqlite($"Data Source={dbPath}");
            if (provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<GatewayOptions>>().Value.Database.EnableSensitiveDataLogging)
                options.EnableSensitiveDataLogging();
        });

        services.AddScoped<IDeviceRepository, DeviceRepository>();
        services.AddScoped<IDataPointRepository, DataPointRepository>();
        services.AddScoped<IRuleRepository, RuleRepository>();
        services.AddScoped<IDataPointTemplateRepository, DataPointTemplateRepository>();
        services.AddScoped<IChannelRepository, ChannelRepository>();
        services.AddScoped<IChannelMappingRepository, ChannelMappingRepository>();

        services.AddSingleton<SimulatorValueStore>();
        services.AddTransient<SimulatorCollectionStrategy>();
        services.AddTransient<ModbusCollectionStrategy>();

        services.AddTransient<LocalFileSendStrategy>();
        services.AddTransient<MqttSendStrategy>();
        services.AddTransient<HttpSendStrategy>();
        services.AddTransient<WebSocketSendStrategy>();

        services.AddSingleton<WebSocketConnectionManager>();

        services.AddSingleton<HttpListenerService>();
        services.AddSingleton<IHttpListenerService>(sp => sp.GetRequiredService<HttpListenerService>());

        services.AddSingleton<CollectionStrategyRegistry>(sp =>
        {
            var registry = new CollectionStrategyRegistry(sp,
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<CollectionStrategyRegistry>>());

            registry.Register<SimulatorCollectionStrategy>(CollectionProtocol.Simulator);
            registry.Register<ModbusCollectionStrategy>(CollectionProtocol.Modbus);

            return registry;
        });

        services.AddSingleton<SendStrategyRegistry>(sp =>
        {
            var registry = new SendStrategyRegistry(sp,
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<SendStrategyRegistry>>());

            registry.Register<LocalFileSendStrategy>(SendProtocol.LocalFile);
            registry.Register<MqttSendStrategy>(SendProtocol.Mqtt);
            registry.Register<HttpSendStrategy>(SendProtocol.Http);
            registry.Register<WebSocketSendStrategy>(SendProtocol.WebSocket);

            return registry;
        });

        services.AddSingleton<ICollectionStrategyRegistry>(sp => sp.GetRequiredService<CollectionStrategyRegistry>());

        services.AddSingleton<ISendStrategyRegistry>(sp => sp.GetRequiredService<SendStrategyRegistry>());


        services.AddSingleton<IRuleEngine, EdgeGateway.Infrastructure.Rules.RuleEngine>();

        services.AddSingleton<DatabaseSeeder>();

        services.AddHttpClient("GatewayHttpClient");

        return services;
    }

}
