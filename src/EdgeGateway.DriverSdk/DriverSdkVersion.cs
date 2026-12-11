// 业务说明：本驱动 SDK 模块定义设备驱动能力、会话与宿主交互契约的宿主与驱动契约，供内置驱动和受控插件按统一方式实现。
namespace EdgeGateway.DriverSdk;

/// <summary>负责驱动能力、会话和宿主交互相关能力，并保持网关内部接口和领域语义一致。 原有设计说明：Version of the public driver contract, independent of the gateway application version.</summary>
public static class DriverSdkVersion
{
    public const string Current = "1.0.0";
}
