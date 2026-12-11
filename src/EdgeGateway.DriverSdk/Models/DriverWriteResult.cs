// 业务说明：本驱动 SDK 模块定义设备驱动能力、会话与宿主交互契约的宿主与驱动契约，供内置驱动和受控插件按统一方式实现。
namespace EdgeGateway.DriverSdk.Models;

/// <summary>承载驱动能力、会话和宿主交互操作的状态和结果，使调用方能区分成功、拒绝与可恢复失败。 原有设计说明：Separates protocol acknowledgement from an optional value read back from the device.</summary>
public sealed record DriverWriteResult(
    bool ProtocolAcknowledged,
    object? ReadbackValue,
    string? ErrorMessage = null);
