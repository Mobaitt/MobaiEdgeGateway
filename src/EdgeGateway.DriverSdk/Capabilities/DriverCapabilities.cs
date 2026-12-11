// 业务说明：本驱动 SDK 模块定义设备驱动能力、会话与宿主交互契约的宿主与驱动契约，供内置驱动和受控插件按统一方式实现。
namespace EdgeGateway.DriverSdk;
/// <summary>
/// 声明设备驱动支持的浏览、轮询、订阅和写入能力。
/// </summary>

[Flags]
public enum DriverCapabilities
{
    None = 0,
    Polling = 1,
    Read = 2,
    Write = 4,
    TcpTransport = 8,
    SerialTransport = 16,
    Simulation = 32,
    SharedConnections = 64,
    Subscription = 128
}
