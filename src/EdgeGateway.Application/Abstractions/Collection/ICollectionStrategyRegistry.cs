using EdgeGateway.Domain.Devices;

namespace EdgeGateway.Application.Abstractions.Collection;

public interface ICollectionStrategyRegistry
{
    ICollectionStrategy Resolve(Device device);

    /// <summary>Legacy enum bridge; new runtime code should resolve using the complete device configuration.</summary>
    ICollectionStrategy Resolve(CollectionProtocol protocol, int deviceId);

    /// <summary>Releases a strategy reference and disposes it when no device operation still owns it.</summary>
    ValueTask ReleaseAsync(CollectionProtocol protocol, int deviceId, ICollectionStrategy strategy);
}
