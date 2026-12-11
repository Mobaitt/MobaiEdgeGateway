using System.Text.Json;

namespace EdgeGateway.Infrastructure.Communication.OpcUa;

internal sealed class OpcUaSubscriptionConfiguration
{
    public bool UseSecurity { get; init; } = true;
    public string? Username { get; init; }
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
