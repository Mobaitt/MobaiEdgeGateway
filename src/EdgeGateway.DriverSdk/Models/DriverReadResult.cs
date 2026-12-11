// 业务说明：本驱动 SDK 模块定义设备驱动能力、会话与宿主交互契约的宿主与驱动契约，供内置驱动和受控插件按统一方式实现。
namespace EdgeGateway.DriverSdk.Models;
/// <summary>
/// 承载设备驱动能力、会话与宿主交互契约操作的结果及状态，使调用方能够区分成功、拒绝和可恢复失败。
/// </summary>

public sealed record DriverReadResult(
    IReadOnlyList<DriverPointValue> Values,
    int RequestedCount,
    bool ConnectionHealthy,
    TimeSpan Duration);
