// 业务说明：本契约模块声明设备驱动能力、会话与宿主交互契约所依赖的接口边界，使应用业务不直接依赖具体协议或存储实现。
using EdgeGateway.DriverSdk.Models;

namespace EdgeGateway.DriverSdk;

/// <summary>负责驱动能力、会话和宿主交互相关能力，并保持网关内部接口和领域语义一致。 原有设计说明：Creates independent protocol sessions from versioned, serialized connection settings.</summary>
public interface IDriverFactory
{
    string DriverId { get; }

    ValueTask<IDriverSession> CreateSessionAsync(
        DriverConnectionContext connection,
        CancellationToken cancellationToken = default);
}
