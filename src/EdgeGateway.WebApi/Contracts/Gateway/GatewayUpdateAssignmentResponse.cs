// 业务说明：定义分配给当前网关的签名升级任务响应，避免代理领取其他网关的发布。
namespace EdgeGateway.WebApi.Contracts.Gateway;
/// <summary>
/// 定义网关设备接入、运行管理与数据服务操作的响应数据契约，向调用方呈现稳定且与内部实体解耦的结果。
/// </summary>

public sealed record GatewayUpdateAssignmentResponse(
    string GatewayId,
    string ReleaseId,
    string Version,
    string ImageReference,
    string Status,
    string? StatusMessage,
    DateTime UpdatedAt);
