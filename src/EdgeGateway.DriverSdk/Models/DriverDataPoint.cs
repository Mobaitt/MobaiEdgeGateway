// 业务说明：本驱动 SDK 模块定义点位配置、实时值、诊断与控制的宿主与驱动契约，供内置驱动和受控插件按统一方式实现。
namespace EdgeGateway.DriverSdk.Models;

/// <summary>负责点位配置、采集诊断和控制相关能力，并保持网关内部接口和领域语义一致。 原有设计说明：Immutable point description passed across the driver SDK boundary.</summary>
public sealed record DriverDataPoint(
    string Id,
    string Tag,
    string Name,
    string Address,
    string DataType,
    string? Unit,
    string ConfigurationJson);
