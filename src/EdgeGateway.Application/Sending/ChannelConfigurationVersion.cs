// 业务说明：本应用模块编排发送通道的数据路由、排队与协议投递的业务流程，集中执行规则校验并通过抽象接口调用运行能力。
using EdgeGateway.Domain.Channels;
using System.Security.Cryptography;
using System.Text.Json;

namespace EdgeGateway.Application.Sending;

/// <summary>
/// 负责发送通道路由、排队和协议投递相关能力，并保持网关内部接口和领域语义一致。
/// Generates a stable destination/configuration fingerprint so queued data from an old channel
/// configuration is never replayed to a newly configured target.
/// </summary>
public static class ChannelConfigurationVersion
{
    /// <summary>
    /// 根据通道配置生成稳定版本标识，用于检测运行时配置变更。
    /// </summary>
    public static string Compute(Channel channel, IEnumerable<ChannelDataPointMapping>? mappingOverride = null)
    {
        var mappings = (mappingOverride ?? channel.DataPointMappings)
            .Where(mapping => mapping.IsEnabled && mapping.DataPointId.HasValue)
            .OrderBy(mapping => mapping.Id)
            .Select(mapping => new
            {
                mapping.Id,
                mapping.DataPointId,
                mapping.IsEnabled,
                mapping.DataPointTag,
                mapping.DataPointName
            })
            .ToArray();

        var configuration = new
        {
            channel.Name,
            channel.Code,
            channel.Protocol,
            channel.Endpoint,
            channel.MqttTopic,
            channel.MqttClientId,
            channel.MqttUsername,
            channel.MqttPassword,
            channel.MqttQos,
            channel.HttpMethod,
            channel.HttpToken,
            channel.HttpTimeout,
            channel.HttpMode,
            channel.WsSubscribeTopic,
            channel.WsHeartbeatInterval,
            channel.FileFormat,
            channel.FilePath,
            channel.SendIntervalMs,
            channel.SendTimeoutMs,
            channel.EnableOfflineStorage,
            channel.MaxRetries,
            Mappings = mappings
        };

        var bytes = JsonSerializer.SerializeToUtf8Bytes(configuration);
        // 默认配置使用原指纹，避免已有可靠队列消息在升级后失效。
        if (channel.Protocol == SendProtocol.Http && channel.HttpMode == "server" && channel.HttpAllowAnonymous)
            bytes = [.. bytes, 1];
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    /// <summary>计算包含启用状态的变更指纹，用于检测通道管理表单是否基于旧配置提交。</summary>
    public static string ComputeState(Channel channel, IEnumerable<ChannelDataPointMapping>? mappingOverride = null)
    {
        var value = $"{Compute(channel, mappingOverride)}|enabled={channel.IsEnabled}";
        return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));
    }
}
