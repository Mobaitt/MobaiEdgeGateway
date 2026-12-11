// 业务说明：本控制器负责已注册边缘网关的查询和心跳接收接口。
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Configuration;
using EdgeGateway.Domain.Gateways;
using EdgeGateway.WebApi.Contracts.Common;
using EdgeGateway.WebApi.Contracts.Gateway;
using EdgeGateway.WebApi.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace EdgeGateway.WebApi.Controllers;

/// <summary>
/// 本控制器负责已注册边缘网关的查询和心跳接收接口。
/// </summary>
[ApiController]
[Route("api/gateway-management")]
[Produces("application/json")]
public sealed class GatewayManagementController(
    IManagedGatewayRepository repository,
    GatewayAgentTokenValidator tokenValidator,
    IOptions<GatewayManagementOptions> options) : ControllerBase
{
    /// <summary>
    /// 查询已注册网关及其最近心跳和运行状态。
    /// </summary>
    [HttpGet("gateways")]
    [Authorize(Policy = GatewayPermissions.SystemAdmin)]
    public async Task<IActionResult> GetGateways(CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var onlineAfter = now.AddSeconds(-options.Value.OfflineThresholdSeconds);
        var gateways = await repository.GetAllAsync(cancellationToken).ConfigureAwait(false);
        var response = gateways.Select(gateway => new ManagedGatewayResponse(
            gateway.GatewayId,
            gateway.Name,
            gateway.Version,
            DateTime.SpecifyKind(gateway.LastHeartbeatAt, DateTimeKind.Utc),
            gateway.LastHeartbeatAt >= onlineAfter && gateway.LastHeartbeatAt <= now.AddMinutes(1),
            gateway.TotalDevices,
            gateway.EnabledDevices,
            gateway.TotalChannels,
            gateway.EnabledChannels,
            gateway.TotalDataPoints)).ToArray();

        return Ok(ApiResponse<IReadOnlyList<ManagedGatewayResponse>>.Ok(response));
    }

    /// <summary>
    /// 验证网关代理身份并记录该网关的心跳与当前运行信息。
    /// </summary>
    [HttpPost("heartbeats")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(ApiResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> ReceiveHeartbeat(
        [FromBody] GatewayHeartbeatRequest request,
        CancellationToken cancellationToken)
    {
        if (options.Value.AgentTokens is not { Count: > 0 })
            return StatusCode(StatusCodes.Status503ServiceUnavailable, ApiResponse.Fail("Gateway heartbeat intake is not configured."));
        if (!tokenValidator.IsValid(request.GatewayId, Request.Headers.Authorization))
            return Unauthorized(ApiResponse.Fail("Invalid gateway agent credentials."));
        if (request.EnabledDevices > request.TotalDevices || request.EnabledChannels > request.TotalChannels)
            return BadRequest(ApiResponse.Fail("Enabled resource counts cannot exceed total counts."));

        await repository.UpsertHeartbeatAsync(new ManagedGateway
        {
            GatewayId = request.GatewayId.Trim(),
            Name = request.Name.Trim(),
            Version = request.Version.Trim(),
            LastHeartbeatAt = DateTime.UtcNow,
            TotalDevices = request.TotalDevices,
            EnabledDevices = request.EnabledDevices,
            TotalChannels = request.TotalChannels,
            EnabledChannels = request.EnabledChannels,
            TotalDataPoints = request.TotalDataPoints
        }, cancellationToken).ConfigureAwait(false);

        return Ok(ApiResponse.Ok("Gateway heartbeat accepted."));
    }
}
