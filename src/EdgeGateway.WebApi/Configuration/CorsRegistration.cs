// 业务说明：本 Web API 模块处理管理端浏览器来源的跨域访问策略的 HTTP 边界，校验请求和访问权限后调用应用业务并返回稳定契约。
using Microsoft.AspNetCore.Cors.Infrastructure;

namespace EdgeGateway.WebApi.Configuration;
/// <summary>
/// 按部署配置生成浏览器跨域访问策略，限制管理界面的允许来源。
/// </summary>

public static class CorsRegistration
{
    public const string PolicyName = "ConfiguredOrigins";

    /// <summary>
    /// 根据配置注册管理端浏览器跨域白名单策略。
    /// </summary>
    public static IServiceCollection AddConfiguredCors(this IServiceCollection services, IConfiguration configuration)
    {
        var allowedOrigins = configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];

        if (allowedOrigins.Any(origin =>
                !Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                uri.AbsolutePath != "/" ||
                !string.IsNullOrEmpty(uri.Query) ||
                !string.IsNullOrEmpty(uri.Fragment)))
        {
            throw new InvalidOperationException("Cors:AllowedOrigins must contain explicit HTTP or HTTPS origins without paths or wildcards.");
        }

        services.AddCors(options => options.AddPolicy(PolicyName, policy =>
        {
            if (allowedOrigins.Length == 0)
                return;

            policy
                .WithOrigins(allowedOrigins)
                .WithMethods("GET", "POST", "PUT", "PATCH", "DELETE", "OPTIONS")
                .WithHeaders("Content-Type", "Authorization", "X-API-Key", "X-CSRF-TOKEN")
                .AllowCredentials();
        }));

        return services;
    }
}
