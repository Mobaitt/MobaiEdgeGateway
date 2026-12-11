// 业务说明：按本机网关身份汇总版本和容量信息，使用专属令牌定时上报中心并处理停止与重试。
using System.Net.Http.Headers;
using System.Net.Http.Json;
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Configuration;
using EdgeGateway.WebApi.Contracts.Gateway;
using Microsoft.Extensions.Options;

namespace EdgeGateway.WebApi.Operations;
/// <summary>
/// 编排网关设备接入、运行管理与数据服务的业务操作，保证校验、状态变更及外部调用按既定顺序完成。
/// </summary>

public sealed class GatewayManagementHeartbeatService(
    IHttpClientFactory httpClientFactory,
    IServiceScopeFactory scopeFactory,
    IOptions<GatewayOptions> gatewayOptions,
    IOptions<GatewayManagementOptions> managementOptions,
    ILogger<GatewayManagementHeartbeatService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var management = managementOptions.Value;
        if (string.IsNullOrWhiteSpace(management.CoordinatorHeartbeatUrl))
            return;

        var endpoint = new Uri(management.CoordinatorHeartbeatUrl, UriKind.Absolute);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(management.HeartbeatIntervalSeconds));

        do
        {
            try
            {
                await SendHeartbeatAsync(endpoint, management.AgentToken, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Could not report gateway heartbeat to coordinator {Endpoint}", endpoint);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    private async Task SendHeartbeatAsync(Uri endpoint, string agentToken, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var devices = (await scope.ServiceProvider.GetRequiredService<IDeviceRepository>()
                .GetAllAsync().ConfigureAwait(false)).ToArray();
        var channels = (await scope.ServiceProvider.GetRequiredService<IChannelRepository>()
                .GetAllAsync().ConfigureAwait(false)).ToArray();
        var identity = gatewayOptions.Value.Identity;
        var requestBody = new GatewayHeartbeatRequest
        {
            GatewayId = identity.Id,
            Name = identity.Name,
            Version = typeof(GatewayManagementHeartbeatService).Assembly.GetName().Version?.ToString() ?? "unknown",
            TotalDevices = devices.Length,
            EnabledDevices = devices.Count(device => device.IsEnabled),
            TotalChannels = channels.Length,
            EnabledChannels = channels.Count(channel => channel.IsEnabled),
            TotalDataPoints = devices.Sum(device => device.DataPoints?.Count ?? 0)
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(requestBody)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", agentToken);

        var client = httpClientFactory.CreateClient("GatewayManagement");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }
}
