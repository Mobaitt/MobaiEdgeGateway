using EdgeGateway.Domain.Devices;

namespace EdgeGateway.Application.Abstractions.Collection;

public interface ICollectionStrategyRegistry
{
    ICollectionStrategy Resolve(CollectionProtocol protocol, int deviceId);
}
