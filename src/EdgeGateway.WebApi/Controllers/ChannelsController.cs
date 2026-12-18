// 业务说明：本控制器负责发送通道和点位映射的管理接口。
using EdgeGateway.Application.Devices;
using EdgeGateway.Application.Sending;
using EdgeGateway.Domain.Channels;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.WebApi.Contracts.Channels;
using EdgeGateway.WebApi.Contracts.Common;
using EdgeGateway.WebApi.Contracts.DataPoints;
using EdgeGateway.WebApi.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EdgeGateway.WebApi.Controllers;

/// <summary>
/// 本控制器负责发送通道和点位映射的管理接口。
/// 发送通道管理接口
/// 提供通道的增删改查，以及数据点绑定操作
/// </summary>
[ApiController]
[Authorize(Policy = GatewayPermissions.ChannelManage)]
[Route("api/[controller]")]
[Produces("application/json")]
public class ChannelsController : ControllerBase
{
    private readonly DeviceManagementService _deviceService;
    private readonly DataSendService _sendService;
    private readonly ILogger<ChannelsController> _logger;

    public ChannelsController(DeviceManagementService deviceService, DataSendService sendService, ILogger<ChannelsController> logger)
    {
        _deviceService = deviceService;
        _sendService   = sendService;
        _logger        = logger;
    }

    /// <summary>获取所有发送通道</summary>
    [HttpGet]
    [ProducesResponseType(typeof(ApiResponse<List<ChannelResponse>>), 200)]
    public async Task<IActionResult> GetAll()
    {
        var channels = await _deviceService.GetAllChannelsAsync();
        var result   = channels.Select(MapToResponse).ToList();
        return Ok(ApiResponse<List<ChannelResponse>>.Ok(result, $"共 {result.Count} 个通道"));
    }

    /// <summary>新增发送通道</summary>
    [HttpPost]
    [ProducesResponseType(typeof(ApiResponse<ChannelResponse>), 201)]
    [ProducesResponseType(typeof(ApiResponse), 400)]
    public async Task<IActionResult> Create([FromBody] CreateChannelRequest req)
    {
        var capability = ChannelCapabilityValidator.Validate(req.Protocol, req.EnableOfflineStorage, req.MqttQos, req.HttpMode);
        if (!capability.IsSupported)
            return BadRequest(new ApiResponse<ChannelResponse>
            {
                Success = false,
                ErrorCode = capability.ErrorCode,
                Message = capability.ErrorMessage ?? "发送通道配置不受支持。"
            });

        var endpoint = req.Endpoint;
        if (req.Protocol == SendProtocol.Http && string.Equals(req.HttpMode, "server", StringComparison.OrdinalIgnoreCase))
        {
            try { endpoint = HttpServerEndpointPath.Normalize(req.Endpoint); }
            catch (FormatException exception) { return BadRequest(ApiResponse.Fail(exception.Message)); }
            if (await HasHttpServerPathConflictAsync(endpoint, null))
                return Conflict(ApiResponse.Fail("HTTP 服务端路径已被其他通道占用。"));
        }

        var channel = new Channel
        {
            Name        = req.Name,
            Code        = req.Code,
            Description = req.Description,
            Protocol    = req.Protocol,
            Endpoint    = endpoint,
            // MQTT 配置
            MqttTopic = req.MqttTopic,
            MqttClientId = req.MqttClientId,
            MqttUsername = req.MqttUsername,
            MqttPassword = string.IsNullOrWhiteSpace(req.MqttPassword) ? null : req.MqttPassword,
            MqttQos = req.MqttQos,
            // HTTP 配置
            HttpMethod = req.HttpMethod,
            HttpToken = string.IsNullOrWhiteSpace(req.HttpToken) ? null : req.HttpToken,
            HttpTimeout = req.HttpTimeout,
            HttpMode = req.HttpMode,
            HttpAllowAnonymous = req.Protocol == SendProtocol.Http && req.HttpMode == "server" &&
                                 req.HttpAllowAnonymous == true,
            // WebSocket 配置
            WsSubscribeTopic = req.WsSubscribeTopic,
            WsHeartbeatInterval = req.WsHeartbeatInterval,
            // 本地文件配置
            FileFormat = req.FileFormat,
            FilePath = req.FilePath,
            IsEnabled = req.IsEnabled,
            SendIntervalMs = req.SendIntervalMs,
            SendTimeoutMs = req.SendTimeoutMs,
            EnableOfflineStorage = req.EnableOfflineStorage,
            MaxRetries = req.MaxRetries
        };

        var created = await _deviceService.CreateChannelAsync(channel);
        await _sendService.RefreshChannelsCacheForceAsync();
        _logger.LogInformation("新增通道：{Name} (ID={Id})", created.Name, created.Id);

        return CreatedAtAction(nameof(GetAll), null,
            ApiResponse<ChannelResponse>.Ok(MapToResponse(created), "通道创建成功"));
    }

    /// <summary>
    /// 批量绑定数据点到通道
    /// 建立"数据点 → 通道"的发送映射关系
    /// </summary>
    /// <param name="channelId">目标通道 ID</param>
    /// <param name="req">包含数据点 ID 列表</param>
    [HttpPost("{channelId:int}/bind-datapoints")]
    [ProducesResponseType(typeof(ApiResponse), 200)]
    [ProducesResponseType(typeof(ApiResponse), 404)]
    public async Task<IActionResult> BindDataPoints(int channelId, [FromBody] BindDataPointsRequest req)
    {
        var mutation = await _deviceService.BindDataPointsToChannelAsync(channelId, req.DataPointIds);
        await _sendService.RefreshChannelsCacheForceAsync();
        _logger.LogInformation("通道 ID={ChannelId} 绑定 {Count} 个数据点", channelId, req.DataPointIds.Count);
        if (mutation is { Applied: false })
            return Accepted(ApiResponse<ChannelMutationResult>.Ok(mutation, "映射已保存，运行时应用待恢复。"));
        return Ok(ApiResponse.Ok($"成功绑定 {req.DataPointIds.Count} 个数据点"));
    }

    /// <summary>
    /// 按页查询发送通道的点位映射，并支持搜索和启用状态筛选。
    /// </summary>
    [HttpGet("{channelId:int}/mappings/paged")]
    [ProducesResponseType(typeof(ApiResponse<PagedResponse<MappingResponse>>), 200)]
    public async Task<IActionResult> GetMappingsPaged(int channelId, [FromQuery] int page = 1, [FromQuery] int pageSize = 50, [FromQuery] string? search = null, [FromQuery] bool? isEnabled = null)
    {
        var (items, total) = await _deviceService.GetPagedChannelMappingsAsync(channelId, page, pageSize, search, isEnabled);
        var result = items.Select(m => new MappingResponse
        {
            Id                 = m.Id,
            ChannelId          = m.ChannelId,
            ChannelName        = m.Channel?.Name ?? string.Empty,
            DataPointId        = m.DataPointId,
            DataPointTag       = m.DataPointTag ?? m.DataPoint?.Tag ?? string.Empty,
            DataPointName      = m.DataPointName ?? m.DataPoint?.Name ?? string.Empty,
            IsEnabled = m.IsEnabled,
            CreatedAt          = m.CreatedAt,
        }).ToList();
        var pagedResult = PagedResponse<MappingResponse>.Create(result, total, page, pageSize);

        return Ok(ApiResponse<PagedResponse<MappingResponse>>.Ok(pagedResult, $"共 {total} 条映射"));
    }

    /// <summary>获取通道的所有数据点映射关系</summary>
    [HttpGet("{channelId:int}/mappings")]
    [ProducesResponseType(typeof(ApiResponse<List<MappingResponse>>), 200)]
    public async Task<IActionResult> GetMappings(int channelId)
    {
        var mappings = await _deviceService.GetChannelMappingsAsync(channelId);
        var result   = mappings.Select(m => new MappingResponse
        {
            Id                 = m.Id,
            ChannelId          = m.ChannelId,
            ChannelName        = m.Channel?.Name ?? string.Empty,
            DataPointId        = m.DataPointId,
            // 优先使用保存的 DataPointTag 和 DataPointName，如果没有则从导航属性获取
            DataPointTag       = m.DataPointTag ?? m.DataPoint?.Tag ?? string.Empty,
            DataPointName      = m.DataPointName ?? m.DataPoint?.Name ?? string.Empty,
            IsEnabled = m.IsEnabled,
            CreatedAt          = m.CreatedAt,
        }).ToList();

        return Ok(ApiResponse<List<MappingResponse>>.Ok(result, $"共 {result.Count} 条映射"));
    }

    /// <summary>删除通道的某个数据点映射</summary>
    [HttpDelete("mappings/{mappingId:int}")]
    [ProducesResponseType(typeof(ApiResponse), 200)]
    public async Task<IActionResult> DeleteMapping(int mappingId)
    {
        var mutation = await _deviceService.DeleteMappingAsync(mappingId);
        await _sendService.RefreshChannelsCacheForceAsync();
        if (mutation is { Applied: false })
            return Accepted(ApiResponse<ChannelMutationResult>.Ok(mutation, "映射已删除，运行时应用待恢复。"));
        return Ok(ApiResponse.Ok("映射关系删除成功"));
    }

    /// <summary>更新通道配置</summary>
    [HttpPut("{channelId:int}")]
    [ProducesResponseType(typeof(ApiResponse<ChannelResponse>), 200)]
    [ProducesResponseType(typeof(ApiResponse), 404)]
    public async Task<IActionResult> Update(int channelId, [FromBody] CreateChannelRequest req)
    {
        var capability = ChannelCapabilityValidator.Validate(req.Protocol, req.EnableOfflineStorage, req.MqttQos, req.HttpMode);
        if (!capability.IsSupported)
            return BadRequest(new ApiResponse<ChannelResponse>
            {
                Success = false,
                ErrorCode = capability.ErrorCode,
                Message = capability.ErrorMessage ?? "发送通道配置不受支持。"
            });

        var channel = await _deviceService.GetAllChannelsAsync();
        var target = channel.FirstOrDefault(c => c.Id == channelId);

        if (target == null)
            return NotFound(ApiResponse.Fail($"通道 ID={channelId} 不存在"));

        // 保存读取时的完整状态；应用服务在持有通道互斥锁后再次核对，拒绝旧表单覆盖并发更新。
        var expectedFingerprint = ChannelConfigurationVersion.ComputeState(target);

        var endpoint = req.Endpoint;
        if (req.Protocol == SendProtocol.Http && string.Equals(req.HttpMode, "server", StringComparison.OrdinalIgnoreCase))
        {
            try { endpoint = HttpServerEndpointPath.Normalize(req.Endpoint); }
            catch (FormatException exception) { return BadRequest(ApiResponse.Fail(exception.Message)); }
            if (await HasHttpServerPathConflictAsync(endpoint, channelId))
                return Conflict(ApiResponse.Fail("HTTP 服务端路径已被其他通道占用。"));
        }

        target.Name = req.Name;
        target.Code = req.Code;
        target.Description = req.Description;
        target.Protocol = req.Protocol;
        target.Endpoint = endpoint;
        // MQTT 配置
        target.MqttTopic = req.MqttTopic;
        target.MqttClientId = req.MqttClientId;
        target.MqttUsername = req.MqttUsername;
        target.MqttPassword = req.ClearMqttPassword
            ? null
            : string.IsNullOrWhiteSpace(req.MqttPassword) ? target.MqttPassword : req.MqttPassword;
        target.MqttQos = req.MqttQos;
        // HTTP 配置
        target.HttpMethod = req.HttpMethod;
        target.HttpToken = req.ClearHttpToken
            ? null
            : string.IsNullOrWhiteSpace(req.HttpToken) ? target.HttpToken : req.HttpToken;
        target.HttpTimeout = req.HttpTimeout;
        target.HttpMode = req.HttpMode;
        target.HttpAllowAnonymous = req.Protocol == SendProtocol.Http && req.HttpMode == "server" &&
                                    (req.HttpAllowAnonymous ?? target.HttpAllowAnonymous);
        // WebSocket 配置
        target.WsSubscribeTopic = req.WsSubscribeTopic;
        target.WsHeartbeatInterval = req.WsHeartbeatInterval;
        // 本地文件配置
        target.FileFormat = req.FileFormat;
        target.FilePath = req.FilePath;
        target.IsEnabled = req.IsEnabled;
        target.SendIntervalMs = req.SendIntervalMs;
        target.SendTimeoutMs = req.SendTimeoutMs;
        target.EnableOfflineStorage = req.EnableOfflineStorage;
        target.MaxRetries = req.MaxRetries;

        var mutation = await _deviceService.UpdateChannelAsync(target, expectedFingerprint);
        await _sendService.RefreshChannelsCacheForceAsync();
        _logger.LogInformation("通道已更新：{Name} (ID={Id})", target.Name, channelId);

        if (!mutation.Applied)
            return Accepted(ApiResponse<ChannelMutationResult>.Ok(mutation, "通道配置已保存，运行时应用待恢复。"));

        return Ok(ApiResponse<ChannelResponse>.Ok(MapToResponse(target), "通道已更新"));
    }

    /// <summary>查询通道配置变更是否已进入当前运行时或可靠队列代际。</summary>
    [HttpGet("operations/{operationId}")]
    [ProducesResponseType(typeof(ApiResponse<ChannelOperationStatus>), 200)]
    [ProducesResponseType(typeof(ApiResponse), 404)]
    public async Task<IActionResult> GetOperationStatus(string operationId, CancellationToken cancellationToken)
    {
        var status = await _deviceService.GetChannelOperationStatusAsync(operationId, cancellationToken);
        return status is null
            ? NotFound(ApiResponse.Fail("通道变更记录不存在。"))
            : Ok(ApiResponse<ChannelOperationStatus>.Ok(status));
    }

    /// <summary>按每个通道最新代际恢复持久操作和实时 Worker 状态，供发送通道页刷新后核对。</summary>
    [HttpGet("operations/latest")]
    [ProducesResponseType(typeof(ApiResponse<IReadOnlyList<ChannelOperationStatus>>), 200)]
    public async Task<IActionResult> GetLatestOperationStatuses(CancellationToken cancellationToken)
    {
        var statuses = await _deviceService.GetLatestChannelOperationStatusesAsync(cancellationToken);
        return Ok(ApiResponse<IReadOnlyList<ChannelOperationStatus>>.Ok(statuses));
    }

    /// <summary>读取单个通道最新代际操作，供映射页刷新后恢复待应用进度。</summary>
    [HttpGet("{channelId:int}/operation-status")]
    [ProducesResponseType(typeof(ApiResponse<ChannelOperationStatus?>), 200)]
    public async Task<IActionResult> GetLatestChannelOperationStatus(int channelId, CancellationToken cancellationToken)
    {
        var status = await _deviceService.GetLatestChannelOperationStatusAsync(channelId, cancellationToken);
        return Ok(ApiResponse<ChannelOperationStatus?>.Ok(status));
    }

    /// <summary>重新校验目标代际后重试需要人工处理的通道变更。</summary>
    [HttpPost("operations/{operationId}/retry")]
    [ProducesResponseType(typeof(ApiResponse<ChannelMutationResult>), 200)]
    [ProducesResponseType(typeof(ApiResponse), 404)]
    [ProducesResponseType(typeof(ApiResponse), 409)]
    public async Task<IActionResult> RetryOperation(string operationId, CancellationToken cancellationToken)
    {
        var result = await _deviceService.RetryChannelOperationAsync(operationId, cancellationToken);
        return result.Applied
            ? Ok(ApiResponse<ChannelMutationResult>.Ok(result, "通道变更已应用。"))
            : Accepted(ApiResponse<ChannelMutationResult>.Ok(result, "通道变更仍在等待恢复。"));
    }

    /// <summary>删除发送通道</summary>
    [HttpDelete("{channelId:int}")]
    [ProducesResponseType(typeof(ApiResponse), 200)]
    [ProducesResponseType(typeof(ApiResponse), 404)]
    public async Task<IActionResult> Delete(int channelId)
    {
        var channel = await _deviceService.GetAllChannelsAsync();
        var target = channel.FirstOrDefault(c => c.Id == channelId);

        if (target == null)
            return NotFound(ApiResponse.Fail($"通道 ID={channelId} 不存在"));

        var mutation = await _deviceService.DeleteChannelAsync(channelId);
        _logger.LogInformation("通道已删除：{Name} (ID={Id})", target.Name, channelId);

        if (!mutation.Applied)
            return Accepted(ApiResponse<ChannelMutationResult>.Ok(mutation, "通道已删除，队列清理待恢复。"));

        return Ok(ApiResponse.Ok("通道已删除"));
    }

    /// <summary>启用/停用发送通道</summary>
    [HttpPatch("{channelId:int}/toggle")]
    [ProducesResponseType(typeof(ApiResponse), 200)]
    [ProducesResponseType(typeof(ApiResponse), 404)]
    public async Task<IActionResult> Toggle(int channelId)
    {
        var channel = await _deviceService.GetAllChannelsAsync();
        var target = channel.FirstOrDefault(c => c.Id == channelId);

        if (target == null)
            return NotFound(ApiResponse.Fail($"通道 ID={channelId} 不存在"));

        if (target.IsEnabled)
        {
            // 当前是启用状态，执行停用操作
            var mutation = await _deviceService.DisableChannelAsync(channelId);
            await _sendService.RefreshChannelsCacheForceAsync();
            _logger.LogInformation("通道已停用：{Name} (ID={Id})", target.Name, channelId);
            if (!mutation.Applied)
                return Accepted(ApiResponse<ChannelMutationResult>.Ok(mutation, "停用配置已保存，运行时应用待恢复。"));
            return Ok(ApiResponse.Ok("通道已停用，发送服务已断开"));
        }
        else
        {
            // 当前是停用状态，执行启用操作
            if (target.Protocol == SendProtocol.Http && string.Equals(target.HttpMode, "server", StringComparison.OrdinalIgnoreCase))
            {
                string endpoint;
                try { endpoint = HttpServerEndpointPath.Normalize(target.Endpoint); }
                catch (FormatException exception) { return Conflict(ApiResponse.Fail(exception.Message)); }
                if (await HasHttpServerPathConflictAsync(endpoint, channelId))
                    return Conflict(ApiResponse.Fail("HTTP 服务端路径已被其他通道占用，无法启用。"));
            }
            var mutation = await _deviceService.EnableChannelAsync(channelId);
            await _sendService.RefreshChannelsCacheForceAsync();
            _logger.LogInformation("通道已启用：{Name} (ID={Id})", target.Name, channelId);
            if (!mutation.Applied)
                return Accepted(ApiResponse<ChannelMutationResult>.Ok(mutation, "启用配置已保存，运行时应用待恢复。"));
            return Ok(ApiResponse.Ok("通道已启用，发送服务已启动"));
        }
    }

    private async Task<bool> HasHttpServerPathConflictAsync(string normalizedEndpoint, int? excludedChannelId)
    {
        var channels = await _deviceService.GetAllChannelsAsync();
        foreach (var channel in channels)
        {
            if (channel.Id == excludedChannelId || channel.Protocol != SendProtocol.Http ||
                !string.Equals(channel.HttpMode, "server", StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                if (string.Equals(HttpServerEndpointPath.Normalize(channel.Endpoint), normalizedEndpoint,
                        StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch (FormatException)
            {
                // 历史非法路径不能占用规范化后的新路径；其运行注册仍会失败并报告诊断状态。
            }
        }
        return false;
    }

    // ==================== 映射方法 ====================

    private ChannelResponse MapToResponse(Channel c)
    {
        var runtime = _sendService.GetChannelRuntimeStatus(c.Id);
        return new ChannelResponse
        {
        Id                   = c.Id,
        Name                 = c.Name,
        Code                 = c.Code,
        Description          = c.Description,
        Protocol             = c.Protocol.ToString(),
        ProtocolValue        = (int)c.Protocol,
        Endpoint             = c.Endpoint,
        // MQTT 配置
        MqttTopic = c.MqttTopic,
        MqttClientId = c.MqttClientId,
        MqttUsername = c.MqttUsername,
        MqttPassword = null,
        HasMqttPassword = !string.IsNullOrEmpty(c.MqttPassword),
        MqttQos = c.MqttQos,
        // HTTP 配置
        HttpMethod = c.HttpMethod,
        HttpToken = null,
        HasHttpToken = !string.IsNullOrEmpty(c.HttpToken),
        HttpTimeout = c.HttpTimeout,
        HttpMode = c.HttpMode,
        HttpAllowAnonymous = c.HttpAllowAnonymous,
        // WebSocket 配置
        WsSubscribeTopic = c.WsSubscribeTopic,
        WsHeartbeatInterval = c.WsHeartbeatInterval,
        // 本地文件配置
        FileFormat = c.FileFormat,
        FilePath = c.FilePath,
        SendIntervalMs = c.SendIntervalMs,
        SendTimeoutMs = c.SendTimeoutMs,
        EnableOfflineStorage = c.EnableOfflineStorage,
        ReliableConfirmationBoundary = ChannelCapabilityValidator.Validate(c).ConfirmationBoundary,
        MaxRetries = c.MaxRetries,
        IsEnabled            = c.IsEnabled,
        MappedDataPointCount = c.DataPointMappings.Count,
        IngressReady = runtime.IngressReady,
        WorkerState = runtime.WorkerState,
        TransportState = runtime.TransportState,
        WorkerRestartCount = runtime.WorkerRestartCount,
        Generation = runtime.Generation,
        ResourcesReleased = runtime.ResourcesReleased,
        LastError = runtime.LastError,
        ConfigurationErrorCode = runtime.ConfigurationErrorCode,
        ConfigurationError = runtime.ConfigurationError,
        LastSuccessAt = runtime.LastSuccessAt,
        NextRetryAt = runtime.NextRetryAt,
        CreatedAt            = c.CreatedAt
        };
    }
}
