namespace EdgeGateway.WebApi.Security;

public static class GatewayPermissions
{
    public const string DeviceRead = "device:read";
    public const string DeviceManage = "device:manage";
    public const string DataPointRead = "datapoint:read";
    public const string DataPointManage = "datapoint:manage";
    public const string DataPointWrite = "datapoint:write";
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
        ChannelManage,
        RuleManage,
        SystemAdmin
    };
}
