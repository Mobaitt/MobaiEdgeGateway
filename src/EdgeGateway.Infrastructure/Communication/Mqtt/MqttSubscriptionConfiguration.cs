using System.Text.Json;

namespace EdgeGateway.Infrastructure.Communication.Mqtt;

internal sealed class MqttSubscriptionConfiguration
{
    public string Topic { get; init; } = "edge/telemetry";
    public string? ClientId { get; init; }
    public string? Username { get; init; }
    public string? Password { get; init; }
    public int Qos { get; init; } = 1;
    public bool UseTls { get; init; }

    public static MqttSubscriptionConfiguration Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new MqttSubscriptionConfiguration();
        return JsonSerializer.Deserialize<MqttSubscriptionConfiguration>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? new MqttSubscriptionConfiguration();
    }
}
