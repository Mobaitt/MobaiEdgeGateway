using EdgeGateway.Domain.Channels;
using System.Security.Cryptography;
using System.Text.Json;

namespace EdgeGateway.Application.Sending;

/// <summary>
/// Generates a stable destination/configuration fingerprint so queued data from an old channel
/// configuration is never replayed to a newly configured target.
/// </summary>
public static class ChannelConfigurationVersion
{
    public static string Compute(Channel channel)
    {
        var mappings = channel.DataPointMappings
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
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
}
