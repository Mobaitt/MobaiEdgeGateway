// 业务说明：本驱动 SDK 模块定义设备驱动能力、会话与宿主交互契约的宿主与驱动契约，供内置驱动和受控插件按统一方式实现。
namespace EdgeGateway.DriverSdk.Models;
/// <summary>
/// 封装驱动读取到的点位值、质量状态和采集时间，供应用层统一处理。
/// </summary>

public sealed record DriverPointValue(
    string PointId,
    object? Value,
    DriverDataQuality Quality,
    DateTimeOffset Timestamp,
    string? ErrorMessage = null,
    object? RawValue = null,
    IReadOnlyList<ushort>? RawRegisters = null);
