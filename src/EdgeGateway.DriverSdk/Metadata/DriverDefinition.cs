// 业务说明：本驱动 SDK 模块定义设备驱动能力、会话与宿主交互契约的宿主与驱动契约，供内置驱动和受控插件按统一方式实现。
namespace EdgeGateway.DriverSdk;

/// <summary>
/// 负责驱动能力、会话和宿主交互相关能力，并保持网关内部接口和领域语义一致。
/// Stable, protocol-neutral metadata for a driver implementation.
/// This contract intentionally has no dependency on application, domain, runtime, or infrastructure assemblies.
/// </summary>
public sealed record DriverDefinition(
    string Id,
    string Name,
    string ProtocolId,
    DriverCapabilities Capabilities,
    int ConfigurationVersion,
    string ConfigurationSchema);
