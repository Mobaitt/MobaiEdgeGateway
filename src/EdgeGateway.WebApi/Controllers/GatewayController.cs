// 业务说明：本控制器承接边缘网关代理的注册、状态和运行信息接口。
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Sending;
using EdgeGateway.WebApi.Contracts.Common;
using EdgeGateway.WebApi.Contracts.Gateway;
using EdgeGateway.WebApi.Security;
using EdgeGateway.Application.Configuration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace EdgeGateway.WebApi.Controllers;

/// <summary>
/// 本控制器承接边缘网关代理的注册、状态和运行信息接口。
/// 网关状态与运行管理接口
/// 提供网关运行状态查询、设备采集任务的动态启停控制
/// </summary>
[ApiController]
[Authorize]
[Route("api/[controller]")]
[Produces("application/json")]
public class GatewayController : ControllerBase
{
    private readonly IDataCollectionRuntime _collectionService;
    private readonly DataSendService _sendService;
    private readonly IDeviceRepository _deviceRepo;
    private readonly IChannelRepository _channelRepo;
    private readonly ILogger<GatewayController> _logger;
    private readonly GatewayIdentityOptions _gatewayIdentity;

    public GatewayController(
        IDataCollectionRuntime collectionService,
        DataSendService sendService,
        IDeviceRepository deviceRepo,
        IChannelRepository channelRepo,
        ILogger<GatewayController> logger,
        IOptions<GatewayOptions>? gatewayOptions = null)
    {
        _collectionService = collectionService;
        _sendService       = sendService;
        _deviceRepo        = deviceRepo;
        _channelRepo       = channelRepo;
        _logger            = logger;
        _gatewayIdentity   = gatewayOptions?.Value.Identity ?? new GatewayIdentityOptions();
    }

    /// <summary>
    /// 获取网关整体运行状态
    /// </summary>
    [Authorize(Policy = GatewayPermissions.DeviceRead)]
    [HttpGet("status")]
    [ProducesResponseType(typeof(ApiResponse<GatewayStatusResponse>), 200)]
    public async Task<IActionResult> GetStatus()
    {
        var allDevices  = (await _deviceRepo.GetAllAsync()).ToList();
        var allChannels = (await _channelRepo.GetAllAsync()).ToList();

        var status = new GatewayStatusResponse
        {
            GatewayId       = _gatewayIdentity.Id,
            GatewayName     = _gatewayIdentity.Name,
            IsRunning       = true,
            TotalDevices    = allDevices.Count,
            EnabledDevices  = allDevices.Count(d => d.IsEnabled),
            TotalChannels   = allChannels.Count,
            EnabledChannels = allChannels.Count(c => c.IsEnabled),
            TotalDataPoints = allDevices.Sum(d => d.DataPoints.Count),
            ServerTime      = DateTime.UtcNow
        };

        return Ok(ApiResponse<GatewayStatusResponse>.Ok(status));
    }

    /// <summary>查看独立 SQLite 可靠遥测队列的积压、死信和容量统计。</summary>
    [Authorize(Policy = GatewayPermissions.SystemAdmin)]
    [HttpGet("reliable-queue")]
    public async Task<IActionResult> GetReliableQueueStatus(CancellationToken cancellationToken)
    {
        var statistics = await _sendService.GetReliableQueueStatisticsAsync(cancellationToken);
        return Ok(ApiResponse<EdgeGateway.Application.Sending.Models.ReliableQueueStatistics>.Ok(statistics));
    }

    /// <summary>
    /// 停止指定设备的采集任务（热停止，不需要重启服务）
    /// </summary>
    /// <param name="deviceId">设备ID</param>
    [Authorize(Policy = GatewayPermissions.DeviceManage)]
    [HttpPost("devices/{deviceId:int}/stop")]
    [ProducesResponseType(typeof(ApiResponse), 200)]
    public async Task<IActionResult> StopDeviceCollection(int deviceId)
    {
        await _collectionService.StopDeviceAsync(deviceId, HttpContext.RequestAborted);
        _logger.LogInformation("通过API停止设备 ID={DeviceId} 的采集任务", deviceId);
        return Ok(ApiResponse.Ok($"设备 ID={deviceId} 采集任务已停止"));
    }

    /// <summary>
    /// 健康检查接口（供负载均衡/监控系统使用）
    /// </summary>
    [Authorize(Policy = GatewayPermissions.SystemAdmin)]
    [HttpGet("health")]
    [ProducesResponseType(200)]
    public IActionResult HealthCheck() =>
        Ok(new { status = "healthy", timestamp = DateTime.UtcNow });
}
