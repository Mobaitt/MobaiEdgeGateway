using EdgeGateway.Application.Abstractions.Drivers;
using EdgeGateway.Domain.Devices;
using EdgeGateway.DriverSdk;
using EdgeGateway.WebApi.Contracts.Common;
using EdgeGateway.WebApi.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EdgeGateway.WebApi.Controllers;

/// <summary>Publishes registered southbound driver IDs, capabilities, and versioned configuration schemas.</summary>
[ApiController]
[Authorize(Policy = GatewayPermissions.DeviceRead)]
[Route("api/[controller]")]
[Produces("application/json")]
public sealed class DriversController(IDriverRegistry drivers) : ControllerBase
{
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
