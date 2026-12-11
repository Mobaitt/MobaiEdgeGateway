using System.Text.Json;

namespace EdgeGateway.Infrastructure.Communication.Drivers.Plugins;

internal sealed record PluginWorkerRequest(string Id, string Operation, JsonElement Payload);
internal sealed record PluginWorkerResponse(string Id, string Kind, JsonElement? Payload = null, string? Error = null);

internal static class PluginWorkerJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public static PluginWorkerRequest CreateRequest<T>(string id, string operation, T payload) =>
        new(id, operation, JsonSerializer.SerializeToElement(payload, Options));

    public static T ReadPayload<T>(JsonElement? payload) =>
        payload is { } value
            ? value.Deserialize<T>(Options) ?? throw new InvalidDataException("Plugin worker returned an empty payload.")
            : throw new InvalidDataException("Plugin worker response did not contain a payload.");
}
