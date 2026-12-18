// 业务说明：统一 HTTP 服务端点的路径规则，确保保存、注册、更新和请求查找使用同一条访问路径。
namespace EdgeGateway.Domain.Channels;

/// <summary>HTTP 数据通道服务端路径规范化规则。</summary>
public static class HttpServerEndpointPath
{
    public const string Prefix = "/api/http-data/";

    /// <summary>把通道配置转换成固定前缀下无歧义的路径；查询串、片段和编码斜杠均禁止。</summary>
    public static string Normalize(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
            throw new FormatException("HTTP 服务端路径不能为空。");

        var path = endpoint.Trim();
        if (path.Contains('?') || path.Contains('#') || path.Contains('\\') || path.Contains('%') ||
            path.Any(char.IsControl))
            throw new FormatException("HTTP 服务端路径不得包含查询、片段、反斜杠、百分号编码或控制字符。");

        string relative;
        if (path.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            relative = path[Prefix.Length..];
        else if (path.StartsWith("/api/http-data", StringComparison.OrdinalIgnoreCase))
            throw new FormatException("HTTP 数据通道路径前缀后须包含斜杠和有效路径名。");
        else
            relative = path.TrimStart('/');

        relative = relative.TrimEnd('/');
        var segments = relative.Split('/');
        if (segments.Length == 0 || segments.Any(segment => segment.Length == 0 || segment is "." or ".."))
            throw new FormatException("HTTP 服务端路径包含空路径段或相对路径段。");
        if (segments.Any(segment => segment.Any(character =>
                !(char.IsLetterOrDigit(character) || character is '-' or '_' or '.' or '~'))))
            throw new FormatException("HTTP 服务端路径只能包含字母、数字、点、下划线、连字符和波浪号。");

        return Prefix + string.Join('/', segments);
    }
}
