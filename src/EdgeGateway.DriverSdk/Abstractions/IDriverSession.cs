// 业务说明：本契约模块声明设备驱动能力、会话与宿主交互契约所依赖的接口边界，使应用业务不直接依赖具体协议或存储实现。
namespace EdgeGateway.DriverSdk;

/// <summary>负责驱动能力、会话和宿主交互相关能力，并保持网关内部接口和领域语义一致。 原有设计说明：Owns one protocol session. Implementations must release sockets, subscriptions, and serial resources on disposal.</summary>
public interface IDriverSession : IAsyncDisposable
{
    bool IsConnected { get; }

    Task ConnectAsync(CancellationToken cancellationToken = default);

    Task DisconnectAsync(CancellationToken cancellationToken = default);
}
