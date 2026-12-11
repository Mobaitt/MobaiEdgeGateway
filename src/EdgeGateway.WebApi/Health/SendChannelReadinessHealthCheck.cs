// 业务说明：检查启用发送通道是否已建立运行时，并将部分通道故障报告为降级而非进程存活失败。
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Sending;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace EdgeGateway.WebApi.Health;

/// <summary>检查当前启用的发送通道是否具备独立运行能力。</summary>
public sealed class SendChannelReadinessHealthCheck(
    IServiceScopeFactory scopeFactory,
    DataSendService sendService) : IHealthCheck
{
    /// <summary>读取启用通道配置并对尚未就绪的通道返回服务降级状态。</summary>
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IChannelRepository>();
        var enabledChannels = (await repository.GetEnabledAsync().ConfigureAwait(false)).ToArray();
        if (enabledChannels.Length == 0)
            return HealthCheckResult.Healthy("No send channels are enabled.");

        var unavailableCount = enabledChannels.Count(channel => !sendService.IsChannelRuntimeRunning(channel.Id));
        if (unavailableCount == 0)
            return HealthCheckResult.Healthy();

        var message = $"{unavailableCount} of {enabledChannels.Length} enabled send channels are unavailable.";
        return unavailableCount == enabledChannels.Length
            ? HealthCheckResult.Unhealthy(message)
            : HealthCheckResult.Degraded(message);
    }
}
