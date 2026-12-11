// 业务说明：本契约模块声明设备驱动能力、会话与宿主交互契约所依赖的接口边界，使应用业务不直接依赖具体协议或存储实现。
using EdgeGateway.Domain.Devices;
using EdgeGateway.DriverSdk;

namespace EdgeGateway.Application.Abstractions.Drivers;

/// <summary>负责驱动能力、会话和宿主交互相关能力，并保持网关内部接口和领域语义一致。 原有设计说明：Application adapter that pairs SDK metadata with the persisted legacy protocol value.</summary>
public sealed record RegisteredDriver(DriverDefinition Definition, CollectionProtocol LegacyProtocol);
