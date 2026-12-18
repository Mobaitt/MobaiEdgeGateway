// 业务说明：本基础设施模块实现网关设备接入、运行管理与数据服务所需的外部技术适配，并通过应用层定义的接口提供能力。
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Abstractions.Rules;
using EdgeGateway.Application.Abstractions.Sending;
using EdgeGateway.Application.Configuration;
using EdgeGateway.Domain.Channels;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Rules;
using EdgeGateway.Infrastructure.Communication;
using EdgeGateway.Infrastructure.Communication.Drivers;
using EdgeGateway.Infrastructure.Communication.Http;
using EdgeGateway.Infrastructure.Communication.LocalFile;
using EdgeGateway.Infrastructure.Communication.Modbus;
using EdgeGateway.Infrastructure.Communication.Mqtt;
using EdgeGateway.Infrastructure.Communication.OpcUa;
using EdgeGateway.Infrastructure.Communication.Simulator;
using EdgeGateway.Infrastructure.Communication.WebSocket;
using EdgeGateway.Infrastructure.Persistence.Repositories;
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Configuration;
using Opc.Ua;
using EdgeGateway.Infrastructure.Communication.Drivers.Plugins;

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
        string dbPath = "gateway.db",
        IConfiguration? configuration = null,
        string? databaseConnectionString = null)
    {
        var driverPlugins = DriverPluginCatalog.Load(configuration);
        var configurationConnection = new SqliteConnectionStringBuilder(databaseConnectionString ?? $"Data Source={dbPath}");
        var configuredTimeout = Math.Clamp(configurationConnection.DefaultTimeout, 1, 120);
        configurationConnection.DefaultTimeout = configuredTimeout;
        var normalizedConnectionString = configurationConnection.ToString();
        services.Configure<GatewayOptions>(options =>
        {
            options.Database.ConnectionString = normalizedConnectionString;
            options.Database.BusyTimeoutSeconds = configuredTimeout;
        });
        services.TryAddSingleton<ITelemetryContext>(provider =>
            new GatewayOpcUaTelemetryContext(provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>()));
        // Factory 同时注册可供请求作用域使用的 DbContext，避免重复注册两套 options。
        services.AddDbContextFactory<GatewayDbContext>((provider, options) =>
        {
            var timeout = Math.Clamp(
                provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<GatewayOptions>>().Value.Database.BusyTimeoutSeconds,
                1, 120);
            options.UseSqlite(normalizedConnectionString, sqlite => sqlite.CommandTimeout(timeout));
            if (provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<GatewayOptions>>().Value.Database.EnableSensitiveDataLogging)
                options.EnableSensitiveDataLogging();
        });

        var configuredConnection = new SqliteConnectionStringBuilder($"Data Source={dbPath}");
        if (configuredConnection.Mode == SqliteOpenMode.Memory)
        {
            services.AddSingleton<IReliableMessageStore, UnavailableReliableMessageStore>();
        }
        else
        {
            var configurationDatabasePath = Path.GetFullPath(configuredConnection.DataSource);
            var reliableQueuePath = Path.Combine(Path.GetDirectoryName(configurationDatabasePath)!, "message-queue.db");
            services.AddSingleton<IReliableMessageStore>(provider =>
            {
                var queueOptions = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<GatewayOptions>>().Value.ReliableQueue;
                return new SqliteReliableMessageStore(
                    reliableQueuePath,
                    queueOptions.WriteLockWaitTimeoutMs,
                    queueOptions.SqliteBusyTimeoutMs,
                    queueOptions.MinimumFreeSpaceBytes);
            });
        }

        services.AddScoped<IDeviceRepository, DeviceRepository>();
        services.AddScoped<IManagedGatewayRepository, ManagedGatewayRepository>();
        services.AddScoped<IGatewayUpdateRepository, GatewayUpdateRepository>();
        services.AddScoped<IDataPointRepository, DataPointRepository>();
        services.AddScoped<IControlCommandAuditStore, ControlCommandAuditStore>();
        services.AddScoped<IRuleRepository, RuleRepository>();
        services.AddScoped<IDataPointTemplateRepository, DataPointTemplateRepository>();
        services.AddScoped<IChannelRepository, ChannelRepository>();
        services.AddScoped<IChannelMappingRepository, ChannelMappingRepository>();

        services.AddSingleton<SimulatorValueStore>();
        services.AddTransient<SimulatorCollectionStrategy>();
        services.AddSingleton<SimulatorDriverFactory>();
        services.AddTransient<ModbusCollectionStrategy>();
        services.AddSingleton<ModbusTcpDriverFactory>();
        services.AddSingleton<ModbusRtuDriverFactory>();
        services.AddTransient<MqttSubscriptionCollectionStrategy>();
        services.AddSingleton<MqttSdkDriverFactory>();
        services.AddTransient<OpcUaSubscriptionCollectionStrategy>();
        services.AddSingleton<OpcUaSdkDriverFactory>();
        services.AddSingleton<ModbusConnectionRuntime>();
        services.AddSingleton<DriverFactory>();
        services.AddSingleton<DriverRegistry>(sp =>
        {
            var drivers = new DriverRegistry();
            BuiltInDriverDefinitions.Register(drivers);
            foreach (var plugin in driverPlugins)
                drivers.RegisterPluginSdk(plugin.FactoryResolver, plugin.Definition, plugin.LegacyProtocol);
            return drivers;
        });
        services.AddSingleton<EdgeGateway.Application.Abstractions.Drivers.IDriverRegistry>(sp =>
            sp.GetRequiredService<DriverRegistry>());

        services.AddTransient<LocalFileSendStrategy>();
        services.AddTransient<MqttSendStrategy>();
        services.AddTransient<HttpSendStrategy>();
        services.AddTransient<WebSocketSendStrategy>();

        services.AddSingleton<WebSocketConnectionManager>();

        services.AddSingleton<HttpListenerService>();
        services.AddSingleton<IHttpListenerService>(sp => sp.GetRequiredService<HttpListenerService>());

        services.AddSingleton<CollectionStrategyRegistry>(sp =>
        {
            return new CollectionStrategyRegistry(
                sp,
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<CollectionStrategyRegistry>>(),
                sp.GetRequiredService<DriverRegistry>(),
                sp.GetRequiredService<DriverFactory>());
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
