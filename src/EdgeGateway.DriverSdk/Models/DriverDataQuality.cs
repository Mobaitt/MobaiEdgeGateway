// 业务说明：本驱动 SDK 模块定义设备驱动能力、会话与宿主交互契约的宿主与驱动契约，供内置驱动和受控插件按统一方式实现。
namespace EdgeGateway.DriverSdk.Models;
/// <summary>
/// 统一表示驱动上报的点位质量，供采集结果映射为网关质量状态。
/// </summary>

public enum DriverDataQuality
{
    Good,
    Uncertain,
    Bad
}
