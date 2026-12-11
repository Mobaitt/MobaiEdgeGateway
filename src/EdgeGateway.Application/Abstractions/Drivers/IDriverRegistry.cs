// 业务说明：本契约模块声明设备驱动能力、会话与宿主交互契约所依赖的接口边界，使应用业务不直接依赖具体协议或存储实现。
using EdgeGateway.Domain.Devices;
using EdgeGateway.DriverSdk;

namespace EdgeGateway.Application.Abstractions.Drivers;
/// <summary>
/// 维护设备驱动能力、会话与宿主交互契约实现的注册和解析，确保运行时按设备或通道配置选用匹配能力。
/// </summary>

public interface IDriverRegistry
{
    IReadOnlyList<RegisteredDriver> GetAll();
    DriverDefinition Resolve(Device device);
}
