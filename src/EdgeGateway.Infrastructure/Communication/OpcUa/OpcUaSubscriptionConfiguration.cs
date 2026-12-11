// 业务说明：本通信适配模块负责OPC UA 设备连接与订阅采集的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using System.Text.Json;

namespace EdgeGateway.Infrastructure.Communication.OpcUa;
/// <summary>
/// 声明OPC UA 设备连接与订阅采集运行所需的配置项，并集中表达默认值及其业务用途。
/// </summary>

internal sealed class OpcUaSubscriptionConfiguration
{
    /// <summary>是否启用 OPC UA 安全策略和加密会话，生产环境应保持开启。</summary>
    public bool UseSecurity { get; init; } = true;
    /// <summary>OPC UA 用户名；证书模式不需要用户名时保持为空。</summary>
    public string? Username { get; init; }
    /// <summary>OPC UA 用户认证口令，应由设备连接的安全配置提供。</summary>
    public string? Password { get; init; }

    public static OpcUaSubscriptionConfiguration Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new OpcUaSubscriptionConfiguration();
        return JsonSerializer.Deserialize<OpcUaSubscriptionConfiguration>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? new OpcUaSubscriptionConfiguration();
    }
}
