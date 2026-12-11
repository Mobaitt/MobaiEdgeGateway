// 业务说明：本契约模块声明设备采集、数据处理与实时快照所依赖的接口边界，使应用业务不直接依赖具体协议或存储实现。
using EdgeGateway.Domain.Devices;

namespace EdgeGateway.Application.Abstractions.Collection;
/// <summary>
/// 维护设备采集、数据处理与实时快照实现的注册和解析，确保运行时按设备或通道配置选用匹配能力。
/// </summary>

public interface ICollectionStrategyRegistry
{
    ICollectionStrategy Resolve(Device device);

    /// <summary>Legacy enum bridge; new runtime code should resolve using the complete device configuration.</summary>
    ICollectionStrategy Resolve(CollectionProtocol protocol, int deviceId);

    /// <summary>Releases a strategy reference and disposes it when no device operation still owns it.</summary>
    ValueTask ReleaseAsync(CollectionProtocol protocol, int deviceId, ICollectionStrategy strategy);
}
