using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.DriverSdk;
using Microsoft.Extensions.DependencyInjection;

namespace EdgeGateway.Infrastructure.Communication.Drivers;

/// <summary>Creates a scoped strategy from a registered compile-time driver and validates device settings.</summary>
public sealed class DriverFactory
{
    internal ICollectionStrategy Create(IServiceProvider scopedServices, DriverRegistration registration, EdgeGateway.Domain.Devices.Device? device)
    {
        Validate(registration, device);

        if (registration.SdkFactoryResolver is { } sdkFactoryResolver)
        {
            var driverFactory = sdkFactoryResolver(scopedServices);
            if (!string.Equals(driverFactory.DriverId, registration.Definition.Id, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"SDK 工厂驱动 ID {driverFactory.DriverId} 与注册 ID {registration.Definition.Id} 不一致。");

            return registration.Definition.Capabilities.HasFlag(DriverCapabilities.Subscription)
                ? new DriverSdkSubscriptionCollectionStrategyAdapter(registration.Definition, driverFactory)
                : new DriverSdkPollingCollectionStrategyAdapter(registration.Definition, driverFactory);
        }

        if (registration.StrategyType is { } strategyType)
            return (ICollectionStrategy)scopedServices.GetRequiredService(strategyType);

        throw new InvalidOperationException($"驱动 {registration.Definition.Id} 没有关联策略或 SDK 工厂。");
    }

    internal void Validate(DriverRegistration registration, EdgeGateway.Domain.Devices.Device? device)
    {
        if (device is not null && registration.ValidateConfiguration?.Invoke(device) is { Length: > 0 } error)
            throw new InvalidOperationException($"驱动 {registration.Definition.Id} 配置无效：{error}");
    }
}
