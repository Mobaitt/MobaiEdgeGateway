using Microsoft.AspNetCore.Cors.Infrastructure;

namespace EdgeGateway.WebApi.Configuration;

public static class CorsRegistration
{
    public const string PolicyName = "ConfiguredOrigins";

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
