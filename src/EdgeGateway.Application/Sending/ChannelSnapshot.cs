// 业务说明：复制通道与映射配置，隔离数据路由快照和 EF 跟踪实体，避免热更新期间旧路由被原地改写。
using EdgeGateway.Domain.Channels;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;

namespace EdgeGateway.Application.Sending;

/// <summary>构造不持有仓储导航对象的通道路由副本。</summary>
internal static class ChannelSnapshot
{
    public static Channel Copy(Channel source)
    {
        var copy = new Channel
        {
            Id = source.Id,
            Name = source.Name,
            Code = source.Code,
            Description = source.Description,
            Protocol = source.Protocol,
            Endpoint = source.Endpoint,
            MqttTopic = source.MqttTopic,
            MqttClientId = source.MqttClientId,
            MqttUsername = source.MqttUsername,
            MqttPassword = source.MqttPassword,
            MqttQos = source.MqttQos,
            HttpMethod = source.HttpMethod,
            HttpToken = source.HttpToken,
            HttpTimeout = source.HttpTimeout,
            HttpMode = source.HttpMode,
            HttpAllowAnonymous = source.HttpAllowAnonymous,
            WsSubscribeTopic = source.WsSubscribeTopic,
            WsHeartbeatInterval = source.WsHeartbeatInterval,
            FileFormat = source.FileFormat,
            FilePath = source.FilePath,
            IsEnabled = source.IsEnabled,
            SendIntervalMs = source.SendIntervalMs,
            SendTimeoutMs = source.SendTimeoutMs,
            EnableOfflineStorage = source.EnableOfflineStorage,
            MaxRetries = source.MaxRetries,
            CreatedAt = source.CreatedAt
        };

        copy.DataPointMappings = source.DataPointMappings.Select(mapping => new ChannelDataPointMapping
        {
            Id = mapping.Id,
            ChannelId = mapping.ChannelId,
            DataPointId = mapping.DataPointId,
            IsEnabled = mapping.IsEnabled,
            DataPointTag = mapping.DataPointTag,
            DataPointName = mapping.DataPointName,
            CreatedAt = mapping.CreatedAt,
            Channel = copy,
            DataPoint = CopyPoint(mapping.DataPoint)
        }).ToList();
        return copy;
    }

    private static DataPoint? CopyPoint(DataPoint? source)
    {
        if (source is null)
            return null;

        return new DataPoint
        {
            Id = source.Id,
            DeviceId = source.DeviceId,
            Name = source.Name,
            Tag = source.Tag,
            Device = source.Device is null
                ? null
                : new Device { Id = source.Device.Id, Name = source.Device.Name }
        };
    }
}
