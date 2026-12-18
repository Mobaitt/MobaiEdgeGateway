// 业务说明：本 Web API 模块处理管理端身份认证、权限校验与凭据保护的 HTTP 边界，校验请求和访问权限后调用应用业务并返回稳定契约。
namespace EdgeGateway.WebApi.Security;
/// <summary>
/// 集中定义网关管理 API 使用的权限名称及其校验规则。
/// </summary>

public static class GatewayPermissions
{
    public const string DeviceRead = "device:read";
    public const string DeviceManage = "device:manage";
    public const string DataPointRead = "datapoint:read";
    public const string DataPointManage = "datapoint:manage";
    public const string DataPointWrite = "datapoint:write";
    public const string ControlAuditRead = "control:audit:read";
    public const string ChannelManage = "channel:manage";
    public const string RuleManage = "rule:manage";
    public const string SystemAdmin = "system:admin";

    public const string PermissionClaim = "permission";

    public static IReadOnlySet<string> All { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        DeviceRead,
        DeviceManage,
        DataPointRead,
        DataPointManage,
        DataPointWrite,
        ControlAuditRead,
        ChannelManage,
        RuleManage,
        SystemAdmin
    };
}
