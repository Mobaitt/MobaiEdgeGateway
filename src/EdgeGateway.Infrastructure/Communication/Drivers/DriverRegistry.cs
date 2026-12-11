// 业务说明：本通信适配模块负责设备驱动能力、会话与宿主交互契约的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using System.Text.Json;
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Abstractions.Drivers;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Modbus;
using EdgeGateway.DriverSdk;
using Microsoft.Extensions.DependencyInjection;

namespace EdgeGateway.Infrastructure.Communication.Drivers;
/// <summary>
/// 关联已注册驱动的协议标识、能力描述和实例创建器。
/// </summary>

internal sealed record DriverRegistration(
    DriverDefinition Definition,
    CollectionProtocol LegacyProtocol,
    Type? StrategyType,
    Func<IServiceProvider, IDriverFactory>? SdkFactoryResolver,
    Func<Device, string?>? ValidateConfiguration);

/// <summary>维护驱动能力、会话和宿主交互实现的注册与解析，供运行时按设备或通道配置选取能力。 原有设计说明：Compile-time driver catalogue. It stores stable IDs, capabilities, schemas, and factories.</summary>
public sealed class DriverRegistry : IDriverRegistry
{
    private readonly object _sync = new();
    private readonly Dictionary<string, DriverRegistration> _registrations = new(StringComparer.OrdinalIgnoreCase);

    public DriverRegistry Register<TStrategy>(
        DriverDefinition definition,
        CollectionProtocol legacyProtocol,
        Func<Device, string?>? validateConfiguration = null)
        where TStrategy : ICollectionStrategy
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.ConfigurationSchema);
        if (definition.ConfigurationVersion < 1)
            throw new ArgumentOutOfRangeException(nameof(definition), "Configuration schema versions start at 1.");

        using (JsonDocument.Parse(definition.ConfigurationSchema)) { }

        var registration = new DriverRegistration(definition, legacyProtocol, typeof(TStrategy), null, validateConfiguration);
        lock (_sync)
            _registrations[definition.Id] = registration;

        return this;
    }

    public DriverRegistry RegisterSdk<TFactory>(
        DriverDefinition definition,
        CollectionProtocol legacyProtocol,
        Func<Device, string?>? validateConfiguration = null)
        where TFactory : IDriverFactory
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.ConfigurationSchema);
        if (definition.ConfigurationVersion < 1)
            throw new ArgumentOutOfRangeException(nameof(definition), "Configuration schema versions start at 1.");

        using (JsonDocument.Parse(definition.ConfigurationSchema)) { }

        var registration = new DriverRegistration(definition, legacyProtocol, null,
            provider => (IDriverFactory)provider.GetRequiredService(typeof(TFactory)), validateConfiguration);
        lock (_sync)
            _registrations[definition.Id] = registration;

        return this;
    }

    internal DriverRegistry RegisterPluginSdk(
        Func<IServiceProvider, IDriverFactory> factoryResolver,
        DriverDefinition definition,
        CollectionProtocol legacyProtocol)
    {
        ArgumentNullException.ThrowIfNull(factoryResolver);
        ValidateDefinition(definition);

        var registration = new DriverRegistration(definition, legacyProtocol, null, factoryResolver, null);
        lock (_sync)
        {
            if (!_registrations.TryAdd(definition.Id, registration))
                throw new InvalidOperationException($"Driver ID '{definition.Id}' is already registered.");
        }

        return this;
    }

    /// <summary>Compatibility bridge for extensions still registering against the old enum.</summary>
    public DriverRegistry RegisterLegacy<TStrategy>(CollectionProtocol protocol)
        where TStrategy : ICollectionStrategy
    {
        var id = GetLegacyDriverId(protocol);
        var capabilities = protocol == CollectionProtocol.Modbus
            ? DriverCapabilities.Polling | DriverCapabilities.Read | DriverCapabilities.Write |
              DriverCapabilities.TcpTransport | DriverCapabilities.SerialTransport
            : DriverCapabilities.None;
        return Register<TStrategy>(new DriverDefinition(
            id,
            protocol.ToString(),
            GetProtocolId(protocol),
            capabilities,
            1,
            "{\"type\":\"object\",\"properties\":{}}"), protocol);
    }

    public IReadOnlyList<RegisteredDriver> GetAll()
    {
        lock (_sync)
            return _registrations.Values
                .Select(registration => new RegisteredDriver(registration.Definition, registration.LegacyProtocol))
                .OrderBy(registration => registration.Definition.Id, StringComparer.Ordinal)
                .ToArray();
    }

    public DriverDefinition Resolve(Device device)
    {
        return ResolveRegistration(device).Definition;
    }

    internal DriverRegistration ResolveRegistration(Device device)
    {
        var id = string.IsNullOrWhiteSpace(device.DriverId)
            ? device.Protocol switch
            {
                CollectionProtocol.Simulator => "simulator",
                CollectionProtocol.Modbus when device.ModbusMode == ModbusConnectionMode.Rtu => "modbus.rtu",
                CollectionProtocol.Modbus when device.ModbusMode == ModbusConnectionMode.Tcp => "modbus.tcp",
                CollectionProtocol.OpcUa => "opcua.client",
                CollectionProtocol.S7 => "s7.client",
                CollectionProtocol.Mqtt => "mqtt.client",
                _ => throw new NotSupportedException($"No driver ID mapping exists for legacy protocol {device.Protocol}.")
            }
            : device.DriverId;

        var registration = GetRequired(id);
        if (registration.LegacyProtocol != device.Protocol)
            throw new InvalidOperationException(
                $"驱动 ID {registration.Definition.Id} 与设备旧协议值 {device.Protocol} 不匹配。");

        if (device.Protocol == CollectionProtocol.Modbus)
        {
            var requiredCapability = device.ModbusMode switch
            {
                ModbusConnectionMode.Tcp => DriverCapabilities.TcpTransport,
                ModbusConnectionMode.Rtu => DriverCapabilities.SerialTransport,
                _ => DriverCapabilities.None
            };
            if (requiredCapability == DriverCapabilities.None ||
                !registration.Definition.Capabilities.HasFlag(requiredCapability))
                throw new InvalidOperationException(
                    $"驱动 ID {registration.Definition.Id} 不支持设备配置的 Modbus 传输方式 {device.ModbusMode}。");
        }
        else if (device.Protocol is CollectionProtocol.Mqtt or CollectionProtocol.OpcUa &&
                 !registration.Definition.Capabilities.HasFlag(DriverCapabilities.Subscription))
        {
            throw new InvalidOperationException($"驱动 ID {registration.Definition.Id} 不支持订阅采集。");
        }

        return registration;
    }

    internal DriverRegistration ResolveRegistration(CollectionProtocol protocol) =>
        GetRequired(GetLegacyDriverId(protocol));

    internal DriverRegistration GetRequired(string id)
    {
        lock (_sync)
        {
            if (_registrations.TryGetValue(id, out var registration))
                return registration;
        }

        throw new NotSupportedException($"南向驱动“{id}”未注册。请检查驱动 ID 或编译期注册配置。");
    }

    private static string GetLegacyDriverId(CollectionProtocol protocol) => protocol switch
    {
        CollectionProtocol.Simulator => "simulator",
        CollectionProtocol.Modbus => "modbus.tcp",
        CollectionProtocol.OpcUa => "opcua.client",
        CollectionProtocol.S7 => "s7.client",
        CollectionProtocol.Mqtt => "mqtt.client",
        _ => throw new NotSupportedException($"No stable driver ID is mapped for legacy protocol {protocol}.")
    };

    private static void ValidateDefinition(DriverDefinition definition)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.ConfigurationSchema);
        if (definition.ConfigurationVersion < 1)
            throw new ArgumentOutOfRangeException(nameof(definition), "Configuration schema versions start at 1.");

        using (JsonDocument.Parse(definition.ConfigurationSchema)) { }
    }

    private static string GetProtocolId(CollectionProtocol protocol) => protocol switch
    {
        CollectionProtocol.Simulator => "simulator",
        CollectionProtocol.Modbus => "modbus",
        CollectionProtocol.OpcUa => "opcua",
        CollectionProtocol.S7 => "s7",
        CollectionProtocol.Mqtt => "mqtt",
        _ => throw new NotSupportedException($"No stable protocol ID is mapped for legacy protocol {protocol}.")
    };
}
