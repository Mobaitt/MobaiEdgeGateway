using EdgeGateway.Domain.Devices;
using EdgeGateway.DriverSdk;

namespace EdgeGateway.Application.Abstractions.Drivers;

public interface IDriverRegistry
{
    IReadOnlyList<RegisteredDriver> GetAll();
    DriverDefinition Resolve(Device device);
}
