// 业务说明：本驱动 SDK 模块定义设备驱动能力、会话与宿主交互契约的宿主与驱动契约，供内置驱动和受控插件按统一方式实现。
namespace EdgeGateway.DriverSdk.Models;
/// <summary>
/// 描述驱动浏览设备地址空间时返回的节点及其层级关系。
/// </summary>

public sealed record DriverBrowseNode(
    string NodeId,
    string DisplayName,
    string? DataType,
    bool HasChildren);
