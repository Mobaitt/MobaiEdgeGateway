// 业务说明：本控制器负责查询宿主已注册驱动及其协议能力。
using EdgeGateway.Application.Abstractions.Drivers;
using EdgeGateway.Domain.Devices;
using EdgeGateway.DriverSdk;
using EdgeGateway.WebApi.Contracts.Common;
using EdgeGateway.WebApi.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EdgeGateway.WebApi.Controllers;

/// <summary>
/// 本控制器负责查询宿主已注册驱动及其协议能力。
/// Publishes registered southbound driver IDs, capabilities, and versioned configuration schemas.
/// </summary>
[ApiController]
[Authorize(Policy = GatewayPermissions.DeviceRead)]
[Route("api/[controller]")]
[Produces("application/json")]
public sealed class DriversController(IDriverRegistry drivers) : ControllerBase
{
    /// <summary>
    /// 列出当前宿主注册的协议驱动、连接方式和采集能力。
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(ApiResponse<IReadOnlyList<DriverDefinitionResponse>>), StatusCodes.Status200OK)]
    public IActionResult GetAll()
    {
        var definitions = drivers.GetAll()
            .Select(registration => new DriverDefinitionResponse(
                registration.Definition.Id,
                registration.Definition.Name,
                registration.LegacyProtocol,
                registration.Definition.Capabilities,
                registration.Definition.ConfigurationVersion,
                registration.Definition.ConfigurationSchema))
            .ToArray();

        return Ok(ApiResponse<IReadOnlyList<DriverDefinitionResponse>>.Ok(definitions, $"Loaded {definitions.Length} drivers"));
    }
}

public sealed record DriverDefinitionResponse(
    string Id,
    string Name,
    CollectionProtocol LegacyProtocol,
    DriverCapabilities Capabilities,
    int ConfigurationVersion,
    string ConfigurationSchema);
