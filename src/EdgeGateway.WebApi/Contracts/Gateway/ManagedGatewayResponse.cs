// 业务说明：定义中心管理页面展示的边缘网关心跳、在线状态、版本和资源数量。
namespace EdgeGateway.WebApi.Contracts.Gateway;
/// <summary>
/// 定义网关设备接入、运行管理与数据服务操作的响应数据契约，向调用方呈现稳定且与内部实体解耦的结果。
/// </summary>

public sealed record ManagedGatewayResponse(
    string GatewayId,
    string Name,
    string Version,
    DateTime LastHeartbeatAt,
    bool IsOnline,
    int TotalDevices,
    int EnabledDevices,
    int TotalChannels,
    int EnabledChannels,
    int TotalDataPoints);
