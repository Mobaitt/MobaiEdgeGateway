// 业务说明：本控制器负责点位模板查询、维护及从设备生成模板的接口。
using EdgeGateway.Application.DataPoints.Templates;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Modbus;
using EdgeGateway.WebApi.Contracts.Common;
using EdgeGateway.WebApi.Contracts.DataPoints;
using EdgeGateway.WebApi.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EdgeGateway.WebApi.Controllers;

/// <summary>
/// 本控制器负责点位模板查询、维护及从设备生成模板的接口。
/// </summary>
[ApiController]
[Authorize]
[Route("api/datapoint-templates")]
public class DataPointTemplatesController : ControllerBase
{
    private readonly DataPointTemplateService _templateService;

    public DataPointTemplatesController(DataPointTemplateService templateService)
    {
        _templateService = templateService;
    }

    /// <summary>
    /// 按采集协议筛选并列出可复用的点位模板。
    /// </summary>
    [Authorize(Policy = GatewayPermissions.DataPointRead)]
    [HttpGet]
    public async Task<IActionResult> GetAll([FromQuery] CollectionProtocol? protocol = null)
    {
        var templates = await _templateService.GetAllAsync(protocol);
        return Ok(ApiResponse<List<DataPointTemplateResponse>>.Ok(
            templates.Select(DataPointTemplateResponse.FromEntity).ToList()));
    }

    /// <summary>
    /// 读取指定点位模板及其点位明细。
    /// </summary>
    [Authorize(Policy = GatewayPermissions.DataPointRead)]
    [HttpGet("{id:int}")]
    public async Task<IActionResult> GetById(int id)
    {
        var template = await _templateService.GetByIdAsync(id);
        return template == null
            ? NotFound(ApiResponse.Fail($"Template ID={id} was not found"))
            : Ok(ApiResponse<DataPointTemplateDetailResponse>.Ok(DataPointTemplateDetailResponse.FromEntityWithPoints(template)));
    }

    /// <summary>
    /// 按页查询点位模板并应用搜索和协议筛选。
    /// </summary>
    [Authorize(Policy = GatewayPermissions.DataPointRead)]
    [HttpGet("paged")]
    public async Task<IActionResult> GetPaged(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? search = null,
        [FromQuery] CollectionProtocol? protocol = null)
    {
        var (items, total) = await _templateService.GetPagedAsync(page, pageSize, search, protocol);
        var result = PagedResponse<DataPointTemplateResponse>.Create(
            items.Select(DataPointTemplateResponse.FromEntity).ToList(), total, page, pageSize);
        return Ok(ApiResponse<PagedResponse<DataPointTemplateResponse>>.Ok(result));
    }

    /// <summary>
    /// 更新点位模板基本信息及其点位映射。
    /// </summary>
    [Authorize(Policy = GatewayPermissions.DataPointManage)]
    [HttpPut("{id:int}")]
    public async Task<IActionResult> Update(int id, [FromBody] UpdateDataPointTemplateRequest request)
    {
        var items = request.Points.Select(point => new EdgeGateway.Domain.DataPoints.DataPointTemplateItem
        {
            Name = point.Name,
            TagSuffix = point.TagSuffix,
            Description = point.Description,
            Address = point.Address,
            DataType = point.DataType,
            Unit = point.Unit,
            Scale = point.Scale,
            Offset = point.Offset,
            ModbusSlaveId = point.ModbusSlaveId,
            ModbusByteOrder = point.ModbusByteOrder,
            RegisterLength = point.RegisterLength,
            IsEnabled = point.IsEnabled,
            IsControllable = point.IsControllable
        }).ToList();
        var template = await _templateService.UpdateAsync(id, request.Name, request.Description, items, HttpContext.RequestAborted);
        return Ok(ApiResponse<DataPointTemplateResponse>.Ok(DataPointTemplateResponse.FromEntity(template), "Template updated"));
    }

    /// <summary>
    /// 根据设备现有点位创建可复用的模板。
    /// </summary>
    [Authorize(Policy = GatewayPermissions.DataPointManage)]
    [HttpPost("from-device/{deviceId:int}")]
    public async Task<IActionResult> CreateFromDevice(int deviceId, [FromBody] CreateDataPointTemplateRequest request)
    {
        var template = await _templateService.CreateFromDeviceAsync(
            deviceId, request.Name, request.Description, HttpContext.RequestAborted);
        return CreatedAtAction(nameof(GetById), new { id = template.Id },
            ApiResponse<DataPointTemplateResponse>.Ok(DataPointTemplateResponse.FromEntity(template), "Template created"));
    }

    /// <summary>
    /// 删除指定点位模板。
    /// </summary>
    [Authorize(Policy = GatewayPermissions.DataPointManage)]
    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id)
    {
        await _templateService.DeleteAsync(id, HttpContext.RequestAborted);
        return Ok(ApiResponse.Ok("Template deleted"));
    }
}
