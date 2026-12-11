using EdgeGateway.Domain.Devices;
using EdgeGateway.DriverSdk;

namespace EdgeGateway.Application.Abstractions.Drivers;

/// <summary>Application adapter that pairs SDK metadata with the persisted legacy protocol value.</summary>
public sealed record RegisteredDriver(DriverDefinition Definition, CollectionProtocol LegacyProtocol);
