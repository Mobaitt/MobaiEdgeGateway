// 业务说明：将健康探针结果压缩为状态和检查项名称，不向匿名探针暴露数据库连接等内部细节。
using System.Text.Json;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace EdgeGateway.WebApi.Health;
/// <summary>
/// 将应用健康检查结果转换为稳定的 HTTP 响应格式。
/// </summary>

internal static class HealthResponseWriter
{
    /// <summary>
    /// 将健康检查状态和检查项写成统一的 HTTP 响应。
    /// </summary>
    public static async Task WriteAsync(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json";
        context.Response.StatusCode = report.Status == HealthStatus.Unhealthy
            ? StatusCodes.Status503ServiceUnavailable
            : StatusCodes.Status200OK;

        var response = new
        {
            status = report.Status.ToString().ToLowerInvariant(),
            checks = report.Entries.Select(entry => new
            {
                name = entry.Key,
                status = entry.Value.Status.ToString().ToLowerInvariant()
            })
        };

        await JsonSerializer.SerializeAsync(context.Response.Body, response, cancellationToken: context.RequestAborted);
    }
}
