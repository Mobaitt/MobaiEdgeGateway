// 业务说明：本通信适配模块负责驱动插件的发现、隔离加载与运行的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using System.Text.Json;

namespace EdgeGateway.Infrastructure.Communication.Drivers.Plugins;
/// <summary>
/// 定义驱动插件的发现、隔离加载与运行操作的请求数据契约，承载业务所需输入并作为接口校验边界。
/// </summary>

internal sealed record PluginWorkerRequest(string Id, string Operation, JsonElement Payload);
/// <summary>
/// 定义驱动插件的发现、隔离加载与运行操作的响应数据契约，向调用方呈现稳定且与内部实体解耦的结果。
/// </summary>
internal sealed record PluginWorkerResponse(string Id, string Kind, JsonElement? Payload = null, string? Error = null);
/// <summary>
/// 集中处理宿主与插件工作进程之间的 JSON 请求及响应序列化。
/// </summary>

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
