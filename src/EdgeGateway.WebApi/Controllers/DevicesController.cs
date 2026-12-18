// 业务说明：本控制器负责设备配置、点位维护、实时数据和控制操作的接口。
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Configuration;
using EdgeGateway.Application.DataPoints;
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.DataPoints.Templates;
using EdgeGateway.Application.Devices;
using EdgeGateway.Application.Devices.Runtime;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Modbus;
using EdgeGateway.WebApi.Contracts.Common;
using EdgeGateway.WebApi.Contracts.DataPoints;
using EdgeGateway.WebApi.Contracts.Devices;
using EdgeGateway.WebApi.Security;
using Microsoft.AspNetCore.Authorization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using System.Security.Claims;

namespace EdgeGateway.WebApi.Controllers;

/// <summary>
/// 本控制器负责设备配置、点位维护、实时数据和控制操作的接口。
/// Device management endpoints.
/// </summary>
[ApiController]
[Authorize]
[Route("api/[controller]")]
[Produces("application/json")]
public class DevicesController : ControllerBase
{
    private readonly DeviceManagementService _deviceService;
    private readonly IDataCollectionRuntime _collectionService;
    private readonly DataPointControlService _dataPointControlService;
    private readonly DataPointDiagnosticService _diagnostics;
    private readonly DataPointTemplateService _templateService;
    private readonly IControlCommandAuditStore _controlCommandAuditStore;
    private readonly ILogger<DevicesController> _logger;
    private readonly string _gatewayId;

    public DevicesController(
        DeviceManagementService deviceService,
        IDataCollectionRuntime collectionService,
        DataPointControlService dataPointControlService,
        DataPointDiagnosticService diagnostics,
        DataPointTemplateService templateService,
        IControlCommandAuditStore controlCommandAuditStore,
        ILogger<DevicesController> logger,
        IOptions<GatewayOptions> gatewayOptions)
    {
        _deviceService = deviceService;
        _collectionService = collectionService;
        _dataPointControlService = dataPointControlService;
        _diagnostics = diagnostics;
        _templateService = templateService;
        _controlCommandAuditStore = controlCommandAuditStore;
        _logger = logger;
        _gatewayId = gatewayOptions.Value.Identity.Id;
    }

    /// <summary>
    /// 查询设备列表，并附带每台设备的运行状态。
    /// </summary>
    [Authorize(Policy = GatewayPermissions.DeviceRead)]
    [HttpGet]
    [ProducesResponseType(typeof(ApiResponse<List<DeviceListItem>>), 200)]
    public async Task<IActionResult> GetAll()
    {
        var devices = await _deviceService.GetAllDevicesAsync();
        var runtimeStatuses = _collectionService.GetAllDeviceRuntimeStatuses();

        var result = devices
            .Select(d => MapToListItem(
                d,
                runtimeStatuses.GetValueOrDefault(d.Id)))
            .ToList();

        return Ok(ApiResponse<List<DeviceListItem>>.Ok(result, $"Loaded {result.Count} devices"));
    }

    /// <summary>
    /// 读取指定设备的通信配置和运行状态详情。
    /// </summary>
    [Authorize(Policy = GatewayPermissions.DeviceRead)]
    [HttpGet("{id:int}")]
    [ProducesResponseType(typeof(ApiResponse<DeviceResponse>), 200)]
    [ProducesResponseType(typeof(ApiResponse), 404)]
    public async Task<IActionResult> GetById(int id)
    {
        var device = await _deviceService.GetDeviceAsync(id);
        if (device == null)
            return NotFound(ApiResponse.Fail($"Device ID={id} was not found"));

        var runtimeStatus = _collectionService.GetDeviceRuntimeStatus(id);
        return Ok(ApiResponse<DeviceResponse>.Ok(MapToDetail(device, runtimeStatus)));
    }

    /// <summary>
    /// 校验协议连接参数并登记新的采集设备。
    /// </summary>
    [Authorize(Policy = GatewayPermissions.DeviceManage)]
    [HttpPost]
    [ProducesResponseType(typeof(ApiResponse<DeviceResponse>), 201)]
    [ProducesResponseType(typeof(ApiResponse), 400)]
    public async Task<IActionResult> Create([FromBody] CreateDeviceRequest req)
    {
        var modbusSettingsError = ValidateModbusSettings(
            req.Protocol, req.ModbusMode, req.ModbusBaudRate, req.ModbusDataBits, req.ModbusParity, req.ModbusStopBits);
        if (modbusSettingsError != null)
            return BadRequest(ApiResponse.Fail(modbusSettingsError));

        var modbusMode = req.Protocol == CollectionProtocol.Modbus
            ? (ModbusConnectionMode)req.ModbusMode
            : ModbusConnectionMode.Tcp;
        var device = new Device
        {
            Name = req.Name,
            Code = req.Code,
            Description = req.Description,
            Protocol = req.Protocol,
            ConnectionId = req.ConnectionId,
            Address = req.Address,
            Port = modbusMode == ModbusConnectionMode.Rtu ? null : req.Port,
            ModbusMode = modbusMode,
            ModbusBaudRate = req.ModbusBaudRate,
            ModbusDataBits = req.ModbusDataBits,
            ModbusParity = (ModbusParity)req.ModbusParity,
            ModbusStopBits = (ModbusStopBits)req.ModbusStopBits,
            PollingIntervalMs = req.PollingIntervalMs,
            IsEnabled = req.IsEnabled,
            ReconnectEnabled = req.ReconnectEnabled,
            ReconnectRetryCount = req.ReconnectRetryCount,
            ReconnectRetryDelayMs = req.ReconnectRetryDelayMs,
            ReconnectIntervalMs = req.ReconnectIntervalMs,
            MaxConsecutiveReadFailures = req.MaxConsecutiveReadFailures,
            ReadFailureWindowSize = req.ReadFailureWindowSize,
            ReadFailureRateThresholdPercent = req.ReadFailureRateThresholdPercent
        };

        var created = await _deviceService.CreateDeviceAsync(device, req.DriverConfigurationJson);
        _logger.LogInformation("Created device: {Name} (ID={Id})", created.Name, created.Id);

        return CreatedAtAction(
            nameof(GetById),
            new { id = created.Id },
            ApiResponse<DeviceResponse>.Ok(MapToDetail(created), "Device created"));
    }

    /// <summary>
    /// 更新设备名称、通信参数、采集周期和重连策略。
    /// </summary>
    [Authorize(Policy = GatewayPermissions.DeviceManage)]
    [HttpPut("{id:int}")]
    [ProducesResponseType(typeof(ApiResponse), 200)]
    [ProducesResponseType(typeof(ApiResponse), 404)]
    public async Task<IActionResult> Update(int id, [FromBody] UpdateDeviceRequest req)
    {
        using var mutationOperation = await _collectionService.BeginDeviceMutationAsync(id, HttpContext.RequestAborted);
        var device = await _deviceService.GetDeviceAsync(id);
        if (device == null)
            return NotFound(ApiResponse.Fail($"Device ID={id} was not found"));

        var modbusSettingsError = ValidateModbusSettings(
            device.Protocol, req.ModbusMode, req.ModbusBaudRate, req.ModbusDataBits, req.ModbusParity, req.ModbusStopBits);
        if (modbusSettingsError != null)
            return BadRequest(ApiResponse.Fail(modbusSettingsError));

        var requestedConnectionId = req.ConnectionId ?? device.ConnectionId;
        var connectionAssignmentChanged = device.ConnectionId != requestedConnectionId;
        var requestedModbusMode = device.Protocol == CollectionProtocol.Modbus
            ? (ModbusConnectionMode)req.ModbusMode
            : ModbusConnectionMode.Tcp;
        var requestedPort = requestedModbusMode == ModbusConnectionMode.Rtu ? null : req.Port;
        device.Name = req.Name;
        device.Description = req.Description;
        device.Address = req.Address;
        device.Port = requestedPort;
        device.ModbusMode = requestedModbusMode;
        device.ModbusBaudRate = req.ModbusBaudRate;
        device.ModbusDataBits = req.ModbusDataBits;
        device.ModbusParity = (ModbusParity)req.ModbusParity;
        device.ModbusStopBits = (ModbusStopBits)req.ModbusStopBits;
        device.PollingIntervalMs = req.PollingIntervalMs;
        device.IsEnabled = req.IsEnabled;
        device.ReconnectEnabled = req.ReconnectEnabled;
        device.ReconnectRetryCount = req.ReconnectRetryCount;
        device.ReconnectRetryDelayMs = req.ReconnectRetryDelayMs;
        device.ReconnectIntervalMs = req.ReconnectIntervalMs;
        device.MaxConsecutiveReadFailures = req.MaxConsecutiveReadFailures;
        device.ReadFailureWindowSize = req.ReadFailureWindowSize;
        device.ReadFailureRateThresholdPercent = req.ReadFailureRateThresholdPercent;
        if (connectionAssignmentChanged)
            device.Connection = null;
        device.ConnectionId = requestedConnectionId;

        await _deviceService.UpdateDeviceAsync(device, req.DriverConfigurationJson, HttpContext.RequestAborted, mutationOperation);

        return Ok(ApiResponse.Ok("Device updated"));
    }

    /// <summary>
    /// 删除指定设备及其所属点位配置。
    /// </summary>
    [Authorize(Policy = GatewayPermissions.DeviceManage)]
    [HttpDelete("{id:int}")]
    [ProducesResponseType(typeof(ApiResponse), 200)]
    [ProducesResponseType(typeof(ApiResponse), 404)]
    public async Task<IActionResult> Delete(int id)
    {
        using var mutationOperation = await _collectionService.BeginDeviceMutationAsync(id, HttpContext.RequestAborted);
        var device = await _deviceService.GetDeviceAsync(id);
        if (device == null)
            return NotFound(ApiResponse.Fail($"Device ID={id} was not found"));

        await _deviceService.DeleteDeviceAsync(id, HttpContext.RequestAborted, mutationOperation);
        _logger.LogInformation("Deleted device: {Name} (ID={Id})", device.Name, id);
        return Ok(ApiResponse.Ok("Device deleted"));
    }

    /// <summary>
    /// 切换设备启用状态，并同步设备采集运行状态。
    /// </summary>
    [Authorize(Policy = GatewayPermissions.DeviceManage)]
    [HttpPatch("{id:int}/toggle")]
    [ProducesResponseType(typeof(ApiResponse), 200)]
    [ProducesResponseType(typeof(ApiResponse), 404)]
    public async Task<IActionResult> Toggle(int id)
    {
        using var mutationOperation = await _collectionService.BeginDeviceMutationAsync(id, HttpContext.RequestAborted);
        var device = await _deviceService.GetDeviceAsync(id);
        if (device == null)
            return NotFound(ApiResponse.Fail($"Device ID={id} was not found"));

        if (device.IsEnabled)
        {
            await _deviceService.DisableDeviceAsync(id, HttpContext.RequestAborted, mutationOperation);
            _logger.LogInformation("Disabled device: {Name} (ID={Id})", device.Name, id);
            return Ok(ApiResponse.Ok("Device disabled and collection stopped"));
        }

        await _deviceService.EnableDeviceAsync(id, HttpContext.RequestAborted, mutationOperation);
        _logger.LogInformation("Enabled device: {Name} (ID={Id})", device.Name, id);
        return Ok(ApiResponse.Ok("Device enabled and collection started"));
    }

    /// <summary>
    /// 查询系统中的点位清单，供跨设备点位管理使用。
    /// </summary>
    [Authorize(Policy = GatewayPermissions.DataPointRead)]
    [HttpGet("datapoints")]
    [ProducesResponseType(typeof(ApiResponse<List<DataPointResponse>>), 200)]
    public async Task<IActionResult> GetAllDataPoints()
    {
        var devices = await _deviceService.GetAllDevicesAsync();
        var allDataPoints = devices
            .SelectMany(d => d.DataPoints.Select(dp => MapDataPointToResponse(dp, d.Name)))
            .ToList();

        return Ok(ApiResponse<List<DataPointResponse>>.Ok(allDataPoints, $"Loaded {allDataPoints.Count} data points"));
    }

    /// <summary>
    /// 按页查询点位并应用搜索与状态筛选条件。
    /// </summary>
    [Authorize(Policy = GatewayPermissions.DataPointRead)]
    [HttpGet("{deviceId:int}/datapoints/paged")]
    [ProducesResponseType(typeof(ApiResponse<DataPointPagedResponse>), 200)]
    public async Task<IActionResult> GetDataPointsPaged(
        int deviceId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? search = null,
        [FromQuery] int? dataType = null,
        [FromQuery] bool? isEnabled = null)
    {
        var device = await _deviceService.GetDeviceAsync(deviceId);
        if (device == null)
            return NotFound(ApiResponse.Fail($"Device ID={deviceId} was not found"));

        var (items, total, enabledTotal) = await _deviceService.GetPagedDataPointsAsync(deviceId, page, pageSize, search, dataType, isEnabled);
        var result = items.Select(dp => MapDataPointToResponse(dp, device.Name)).ToList();
        var pagedResult = new DataPointPagedResponse
        {
            Items = result,
            Total = total,
            Page = page,
            PageSize = pageSize,
            EnabledTotal = enabledTotal
        };

        return Ok(ApiResponse<DataPointPagedResponse>.Ok(pagedResult, $"Loaded {total} data points"));
    }

    /// <summary>
    /// 读取指定设备关联的全部点位配置。
    /// </summary>
    [Authorize(Policy = GatewayPermissions.DataPointRead)]
    [HttpGet("{deviceId:int}/datapoints")]
    [ProducesResponseType(typeof(ApiResponse<List<DataPointResponse>>), 200)]
    public async Task<IActionResult> GetDataPoints(int deviceId)
    {
        var device = await _deviceService.GetDeviceAsync(deviceId);
        if (device == null)
            return NotFound(ApiResponse.Fail($"Device ID={deviceId} was not found"));

        var dataPoints = await _deviceService.GetDataPointsAsync(deviceId);
        var result = dataPoints.Select(dp => MapDataPointToResponse(dp, device.Name)).ToList();

        return Ok(ApiResponse<List<DataPointResponse>>.Ok(result, $"Loaded {result.Count} data points"));
    }

    /// <summary>
    /// 解析上传的点位文件并将有效点位导入指定设备。
    /// </summary>
    [Authorize(Policy = GatewayPermissions.DataPointManage)]
    [HttpPost("{deviceId:int}/datapoints/import")]
    [ProducesResponseType(typeof(ApiResponse<DataPointImportResult>), 200)]
    public async Task<IActionResult> ImportDataPoints(
        int deviceId,
        [FromBody] ImportDataPointsRequest request,
        CancellationToken cancellationToken)
    {
        using var mutationOperation = await _collectionService.BeginDeviceMutationAsync(deviceId, cancellationToken);
        var device = await _deviceService.GetDeviceAsync(deviceId);
        if (device == null)
            return NotFound(ApiResponse.Fail($"Device ID={deviceId} was not found"));

        var points = new List<DataPoint>(request.Items.Count);
        for (var index = 0; index < request.Items.Count; index++)
        {
            var item = request.Items[index];
            var row = index + 1;
            if (string.IsNullOrWhiteSpace(item.Name) || string.IsNullOrWhiteSpace(item.Tag) || string.IsNullOrWhiteSpace(item.Address))
                return BadRequest(ApiResponse.Fail($"第 {row} 个点位的名称、Tag 和地址不能为空"));
            if (!Enum.IsDefined(typeof(DataValueType), item.DataType))
                return BadRequest(ApiResponse.Fail($"第 {row} 个点位的数据类型无效"));
            if (!double.IsFinite(item.Scale) || !double.IsFinite(item.Offset))
                return BadRequest(ApiResponse.Fail($"第 {row} 个点位的倍率或偏移不是有效数值"));

            var point = new DataPoint
            {
                DeviceId = deviceId,
                Name = item.Name.Trim(),
                Tag = item.Tag.Trim(),
                Description = item.Description,
                Address = item.Address.Trim(),
                DataType = item.DataType,
                Unit = item.Unit,
                Scale = item.Scale,
                Offset = item.Offset,
                ModbusSlaveId = item.ModbusSlaveId,
                ModbusByteOrder = item.ModbusByteOrder,
                RegisterLength = item.RegisterLength,
                IsEnabled = item.IsEnabled,
                IsControllable = item.IsControllable,
                ControlPolicyVersion = 0,
                ControlMin = item.ControlMin,
                ControlMax = item.ControlMax,
                ControlTolerance = item.ControlTolerance
            };

            if (device.Protocol == CollectionProtocol.Modbus)
            {
                var error = ModbusPointConfiguration.Normalize(point);
                if (error != null)
                    return BadRequest(ApiResponse.Fail($"第 {row} 个点位：{error}"));
            }

            points.Add(point);
        }

        var result = await _deviceService.ImportDataPointsAsync(device, points, cancellationToken, mutationOperation);
        return Ok(ApiResponse<DataPointImportResult>.Ok(result, "点位导入完成"));
    }

    /// <summary>
    /// 将点位模板中的配置应用到指定设备。
    /// </summary>
    [Authorize(Policy = GatewayPermissions.DataPointManage)]
    [HttpPost("{deviceId:int}/datapoints/templates/{templateId:int}/apply")]
    public async Task<IActionResult> ApplyDataPointTemplate(
        int deviceId,
        int templateId,
        [FromBody] ApplyDataPointTemplateRequest? request = null)
    {
        var result = await _templateService.ApplyAsync(
            deviceId,
            templateId,
            request?.OverwriteExisting ?? false,
            HttpContext.RequestAborted);
        return Ok(ApiResponse<ApplyTemplateResult>.Ok(result, "Template applied"));
    }

    /// <summary>
    /// 读取指定设备最近一次采集到的实时点位值。
    /// </summary>
    [Authorize(Policy = GatewayPermissions.DataPointRead)]
    [HttpGet("{deviceId:int}/datapoints/realtime")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(ApiResponse<List<DataPointRealtimeResponse>>), 200)]
    public async Task<IActionResult> GetDeviceRealtimeData(int deviceId)
    {
        var realtimeData = _collectionService.GetDeviceRealtimeData(deviceId);
        var pointTypes = (await _deviceService.GetDataPointsAsync(deviceId))
            .ToDictionary(point => point.Id, point => point.DataType);
        var result = realtimeData.Select(d => new DataPointRealtimeResponse
        {
            DataPointId = d.DataPointId,
            Tag = d.Tag,
            Value = pointTypes.TryGetValue(d.DataPointId, out var dataType) ? ToExactResponseValue(dataType, d.Value) : d.Value,
            ExactValue = pointTypes.TryGetValue(d.DataPointId, out var exactType) &&
                         (exactType is DataValueType.Int64 or DataValueType.UInt64)
                ? Convert.ToString(d.Value, System.Globalization.CultureInfo.InvariantCulture)
                : null,
            Quality = d.Quality.ToString(),
            ErrorMessage = d.ErrorMessage,
            Timestamp = d.Timestamp
        }).ToList();

        return Ok(ApiResponse<List<DataPointRealtimeResponse>>.Ok(result, $"Loaded {result.Count} realtime values"));
    }

    /// <summary>
    /// 对指定设备点位执行一次诊断读取并返回解析与通信结果。
    /// </summary>
    [Authorize(Policy = GatewayPermissions.DataPointRead)]
    [HttpPost("{deviceId:int}/datapoints/{dataPointId:int}/read")]
    [ProducesResponseType(typeof(ApiResponse<DataPointDiagnosticResponse>), 200)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Diagnose(int deviceId, int dataPointId, CancellationToken cancellationToken)
    {
        var result = await _diagnostics.ReadAsync(deviceId, dataPointId, cancellationToken);
        var point = result.Point;
        ModbusAddress? address = result.Device.Protocol == CollectionProtocol.Modbus ? ModbusAddress.Parse(point.Address) : null;
        var order = address?.FunctionCode is 1 or 2 ? null : point.RegisterLength switch {
            1 => point.ModbusByteOrder == ModbusByteOrder.BADC ? "BA" : "AB",
            2 => point.ModbusByteOrder?.ToString() ?? "ABCD",
            _ => point.ModbusByteOrder switch { ModbusByteOrder.BADC => "BADCFEHG", ModbusByteOrder.CDAB => "GHEFCDAB", ModbusByteOrder.DCBA => "HGFEDCBA", _ => "ABCDEFGH" }
        };
        return Ok(ApiResponse<DataPointDiagnosticResponse>.Ok(new DataPointDiagnosticResponse {
            DataPointId = point.Id, Tag = point.Tag, Address = point.Address, DataType = point.DataType.GetLabel(),
            ByteOrder = address.HasValue ? order : null, FunctionCode = address?.FunctionCode, RegisterOffset = address?.Offset,
            BitIndex = address?.BitIndex, SlaveId = address.HasValue ? point.ModbusSlaveId ?? 1 : null,
            Registers = result.Sample.RawRegisters, RegistersHex = result.Sample.RawRegisters?.Select(value => value.ToString("X4")).ToArray(),
            RawValue = result.Sample.RawValue ?? result.Sample.Value, Value = result.Sample.Value, Scale = point.Scale, Offset = point.Offset,
            Quality = result.Sample.Quality.ToString(), ErrorMessage = result.Sample.ErrorMessage, Timestamp = result.Sample.Timestamp, DurationMs = result.DurationMs
        }));
    }

    /// <summary>
    /// 校验点位地址和解析参数后，将新点位关联到设备。
    /// </summary>
    [Authorize(Policy = GatewayPermissions.DataPointManage)]
    [HttpPost("{deviceId:int}/datapoints")]
    [ProducesResponseType(typeof(ApiResponse<DataPointResponse>), 201)]
    public async Task<IActionResult> CreateDataPoint(int deviceId, [FromBody] CreateDataPointRequest req)
    {
        using var mutationOperation = await _collectionService.BeginDeviceMutationAsync(deviceId, HttpContext.RequestAborted);
        var device = await _deviceService.GetDeviceAsync(deviceId);
        if (device == null)
            return NotFound(ApiResponse.Fail($"Device ID={deviceId} was not found"));

        var dataPoint = new DataPoint
        {
            DeviceId = deviceId,
            Name = req.Name,
            Tag = req.Tag,
            Description = req.Description,
            Address = req.Address,
            DataType = req.DataType,
            Unit = req.Unit,
            Scale = req.Scale,
            Offset = req.Offset,
            ModbusSlaveId = req.ModbusSlaveId,
            ModbusByteOrder = req.ModbusByteOrder,
            RegisterLength = req.RegisterLength,
            IsEnabled = req.IsEnabled,
            IsControllable = req.IsControllable,
            ControlPolicyVersion = 0,
            ControlMin = req.ControlMin,
            ControlMax = req.ControlMax,
            ControlTolerance = req.ControlTolerance
        };

        if (!double.IsFinite(dataPoint.Scale) || !double.IsFinite(dataPoint.Offset))
            return BadRequest(ApiResponse.Fail("Scale and offset must be finite numbers"));
        if (device.Protocol == CollectionProtocol.Modbus)
        {
            var error = ModbusPointConfiguration.Normalize(dataPoint);
            if (error != null) return BadRequest(ApiResponse.Fail(error));
        }

        var created = await _deviceService.CreateDataPointAsync(dataPoint, HttpContext.RequestAborted, mutationOperation);

        return CreatedAtAction(
            nameof(GetDataPoints),
            new { deviceId },
            ApiResponse<DataPointResponse>.Ok(MapDataPointToResponse(created, device.Name), "Data point created"));
    }

    /// <summary>
    /// 更新设备点位的名称、地址、类型及控制配置。
    /// </summary>
    [Authorize(Policy = GatewayPermissions.DataPointManage)]
    [HttpPut("{deviceId:int}/datapoints/{dataPointId:int}")]
    [ProducesResponseType(typeof(ApiResponse), 200)]
    [ProducesResponseType(typeof(ApiResponse), 404)]
    public async Task<IActionResult> UpdateDataPoint(int deviceId, int dataPointId, [FromBody] UpdateDataPointRequest req)
    {
        using var mutationOperation = await _collectionService.BeginDeviceMutationAsync(deviceId, HttpContext.RequestAborted);
        var device = await _deviceService.GetDeviceAsync(deviceId);
        if (device == null)
            return NotFound(ApiResponse.Fail($"Device ID={deviceId} was not found"));

        var dataPoint = await _deviceService.GetDataPointAsync(dataPointId);
        if (dataPoint == null || dataPoint.DeviceId != deviceId)
            return NotFound(ApiResponse.Fail($"Data point ID={dataPointId} was not found"));

        var oldScale = dataPoint.Scale;
        var oldOffset = dataPoint.Offset;
        var oldDataType = dataPoint.DataType;
        var oldTag = dataPoint.Tag;
        var oldAddress = dataPoint.Address;
        var oldUnit = dataPoint.Unit;
        var oldSlaveId = dataPoint.ModbusSlaveId;
        var oldByteOrder = dataPoint.ModbusByteOrder;
        var oldRegisterLength = dataPoint.RegisterLength;
        var oldEnabled = dataPoint.IsEnabled;
        var oldControllable = dataPoint.IsControllable;

        if (req.Scale.HasValue) dataPoint.Scale = req.Scale.Value;
        if (req.Offset.HasValue) dataPoint.Offset = req.Offset.Value;
        if (req.Name != null) dataPoint.Name = req.Name;
        if (req.Description != null) dataPoint.Description = req.Description;
        if (req.Tag != null) dataPoint.Tag = req.Tag;
        if (req.Address != null) dataPoint.Address = req.Address;
        if (req.DataType.HasValue) dataPoint.DataType = req.DataType.Value;
        if (req.Unit != null) dataPoint.Unit = req.Unit;
        if (req.ModbusSlaveId.HasValue) dataPoint.ModbusSlaveId = req.ModbusSlaveId.Value;
        if (req.ModbusByteOrder.HasValue) dataPoint.ModbusByteOrder = req.ModbusByteOrder.Value;
        if (req.RegisterLength.HasValue) dataPoint.RegisterLength = req.RegisterLength.Value;
        if (req.IsEnabled.HasValue) dataPoint.IsEnabled = req.IsEnabled.Value;
        if (req.IsControllable.HasValue) dataPoint.IsControllable = req.IsControllable.Value;
        var controlPolicyChanged = false;
        var oldMin = dataPoint.ControlMin;
        var oldMax = dataPoint.ControlMax;
        var oldTolerance = dataPoint.ControlTolerance;
        if (req.HasControlMin) dataPoint.ControlMin = req.ControlMin;
        if (req.HasControlMax) dataPoint.ControlMax = req.ControlMax;
        if (req.HasControlTolerance) dataPoint.ControlTolerance = req.ControlTolerance;
        controlPolicyChanged |= !string.Equals(oldMin, dataPoint.ControlMin, StringComparison.Ordinal) ||
                                !string.Equals(oldMax, dataPoint.ControlMax, StringComparison.Ordinal) ||
                                !string.Equals(oldTolerance, dataPoint.ControlTolerance, StringComparison.Ordinal);
        controlPolicyChanged |= !string.Equals(oldTag, dataPoint.Tag, StringComparison.Ordinal) ||
                                !string.Equals(oldAddress, dataPoint.Address, StringComparison.Ordinal) ||
                                !string.Equals(oldUnit, dataPoint.Unit, StringComparison.Ordinal) ||
                                oldSlaveId != dataPoint.ModbusSlaveId || oldByteOrder != dataPoint.ModbusByteOrder ||
                                oldRegisterLength != dataPoint.RegisterLength || oldEnabled != dataPoint.IsEnabled ||
                                oldControllable != dataPoint.IsControllable;
        if (req.Scale.HasValue && req.Scale.Value != oldScale) controlPolicyChanged = true;
        if (req.Offset.HasValue && req.Offset.Value != oldOffset) controlPolicyChanged = true;
        if (req.DataType.HasValue && req.DataType.Value != oldDataType) controlPolicyChanged = true;
        if (!double.IsFinite(dataPoint.Scale) || !double.IsFinite(dataPoint.Offset))
            return BadRequest(ApiResponse.Fail("Scale and offset must be finite numbers"));
        if (device.Protocol == CollectionProtocol.Modbus)
        {
            var error = ModbusPointConfiguration.Normalize(dataPoint);
            if (error != null) return BadRequest(ApiResponse.Fail(error));
        }

        if (controlPolicyChanged)
            dataPoint.ControlPolicyVersion = checked(dataPoint.ControlPolicyVersion + 1);

        await _deviceService.UpdateDataPointAsync(dataPoint, HttpContext.RequestAborted, mutationOperation);

        return Ok(ApiResponse.Ok("Data point updated"));
    }

    /// <summary>
    /// 删除指定设备下的点位配置。
    /// </summary>
    [Authorize(Policy = GatewayPermissions.DataPointManage)]
    [HttpDelete("{deviceId:int}/datapoints/{dataPointId:int}")]
    [ProducesResponseType(typeof(ApiResponse), 200)]
    public async Task<IActionResult> DeleteDataPoint(int deviceId, int dataPointId)
    {
        using var mutationOperation = await _collectionService.BeginDeviceMutationAsync(deviceId, HttpContext.RequestAborted);
        var device = await _deviceService.GetDeviceAsync(deviceId);
        if (device is null)
            return NotFound(ApiResponse.Fail($"Device ID={deviceId} was not found"));

        var dataPoint = await _deviceService.GetDataPointAsync(dataPointId);
        if (dataPoint is null || dataPoint.DeviceId != deviceId)
            return NotFound(ApiResponse.Fail($"Data point ID={dataPointId} was not found for device ID={deviceId}"));

        await _deviceService.DeleteDataPointAsync(deviceId, dataPointId, HttpContext.RequestAborted, mutationOperation);

        return Ok(ApiResponse.Ok("Data point deleted"));
    }

    /// <summary>
    /// 按点位编码提交控制值，并由应用服务校验写入权限后下发。
    /// </summary>
    [Authorize(Policy = GatewayPermissions.DataPointWrite)]
    [HttpPost("datapoints/control")]
    [ProducesResponseType(typeof(ApiResponse<DataPointRealtimeResponse>), 200)]
    [ProducesResponseType(typeof(ApiResponse), 404)]
    public async Task<IActionResult> ControlDataPointByTag([FromBody] ControlDataPointRequest req)
    {
        var controlValue = ConvertJsonValue(req.Value);
        var actor = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub") ?? User.Identity?.Name ?? "unknown";
        var commandId = string.IsNullOrWhiteSpace(req.CommandId) ? Guid.NewGuid().ToString("N") : req.CommandId.Trim();
        var valueMode = req.ValueMode ?? ControlValueMode.Raw;
        _logger.LogInformation("Point control requested by {Actor}: Tag={Tag}", actor, req.Tag);

        ControlExecutionResult result;
        try
        {
            result = await _dataPointControlService.ControlByTagWithResultAsync(
                req.Tag, controlValue, HttpContext.RequestAborted, actor, commandId, valueMode, req.ExpiresAt);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Point control failed for {Actor}: Tag={Tag}", actor, req.Tag);
            throw;
        }

        _logger.LogInformation("Point control confirmed for {Actor}: DeviceId={DeviceId}, PointId={PointId}, Tag={Tag}",
            actor, result.DeviceId, result.DataPointId, result.Tag);

        var responseType = result.DataType ?? DataValueType.String;
        var response = new DataPointRealtimeResponse
        {
            DataPointId = result.DataPointId,
            CommandId = result.CommandId,
            Tag = result.Tag,
            Value = ToExactResponseValue(responseType, result.DisplayValue),
            ExactValue = responseType is DataValueType.Int64 or DataValueType.UInt64
                ? Convert.ToString(result.DisplayValue, System.Globalization.CultureInfo.InvariantCulture)
                : null,
            ValueMode = result.ValueMode?.ToString(),
            RequestedValue = result.RequestedValue,
            TargetRawValue = result.TargetRawValue,
            TargetEngineeringValue = result.TargetEngineeringValue,
            ActualRawValue = result.ActualRawValue,
            ActualEngineeringValue = result.ActualEngineeringValue,
            PolicyVersion = result.PolicyVersion,
            ConnectionVersion = result.ConnectionVersion,
            RequestFingerprint = result.RequestFingerprint,
            TargetFingerprint = result.TargetFingerprint,
            EvidenceStatus = result.EvidenceStatus,
            IsReplay = result.IsReplay,
            ReadBackAt = result.ReadBackAt,
            CompletedAt = result.CompletedAt,
            Unit = result.Unit,
            Outcome = result.Outcome,
            Quality = result.Quality ?? string.Empty,
            Timestamp = (result.ReadBackAt ?? result.CompletedAt ?? result.CreatedAt).UtcDateTime
        };

        return Ok(ApiResponse<DataPointRealtimeResponse>.Ok(response, "Data point control succeeded"));
    }

    /// <summary>按权限分页查询控制操作日志；普通写入用户只能查看自己的记录。</summary>
    [HttpGet("datapoints/control-commands")]
    [ProducesResponseType(typeof(ApiResponse<PagedResponse<ControlCommandAuditLogResponse>>), 200)]
    public async Task<IActionResult> GetControlCommandAuditLogs(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] int? deviceId = null,
        [FromQuery] int? dataPointId = null,
        [FromQuery] string? status = null,
        CancellationToken cancellationToken = default)
    {
        if (page < 1 || pageSize is < 1 or > 100)
            return BadRequest(ApiResponse.Fail("分页参数无效；页码需大于 0，每页最多 100 条。"));
        if (deviceId is <= 0 || dataPointId is <= 0)
            return BadRequest(ApiResponse.Fail("设备编号和点位编号必须大于 0。"));
        if (!string.IsNullOrWhiteSpace(status) && status is not ("Writing" or "Confirmed" or "Mismatch" or "Unknown" or "Rejected"))
            return BadRequest(ApiResponse.Fail("控制日志状态筛选值无效。"));

        var actor = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub") ?? User.Identity?.Name;
        var canReadOwn = User.HasClaim(GatewayPermissions.PermissionClaim, GatewayPermissions.DataPointWrite);
        var canReadAudit = User.HasClaim(GatewayPermissions.PermissionClaim, GatewayPermissions.ControlAuditRead) ||
                           User.HasClaim(GatewayPermissions.PermissionClaim, GatewayPermissions.SystemAdmin);
        if (!canReadOwn && !canReadAudit || (!canReadAudit && string.IsNullOrWhiteSpace(actor)))
            return Forbid();

        var (items, total) = await _controlCommandAuditStore.GetPagedForGatewayAsync(
            _gatewayId, canReadAudit ? null : actor, deviceId, dataPointId, status, page, pageSize, cancellationToken);
        var result = items.Select(item => new ControlCommandAuditLogResponse(
            item.Audit.CommandId,
            item.Audit.GatewayId ?? _gatewayId,
            item.Audit.DeviceId,
            item.DeviceName,
            item.Audit.DataPointId,
            item.DataPointName,
            item.Audit.Tag,
            item.Audit.Actor,
            item.Audit.Status,
            new DateTimeOffset(DateTime.SpecifyKind(item.Audit.CreatedAt, DateTimeKind.Utc)),
            new DateTimeOffset(DateTime.SpecifyKind(item.Audit.UpdatedAt, DateTimeKind.Utc)),
            ParseAuditJson(item.Audit.TargetValueJson),
            ParseAuditJson(item.Audit.ResultValueJson),
            item.Audit.FailureCode,
            item.Audit.FailureMessage)).ToList();
        Response.Headers.CacheControl = "no-store";
        var paged = PagedResponse<ControlCommandAuditLogResponse>.Create(result, total, page, pageSize);
        return Ok(ApiResponse<PagedResponse<ControlCommandAuditLogResponse>>.Ok(paged));
    }

    /// <summary>读取当前网关的控制命令审计；不连接驱动、不触碰运行状态。</summary>
    [HttpGet("datapoints/control-commands/{commandId}")]
    [ProducesResponseType(typeof(ApiResponse<ControlCommandStatusResponse>), 200)]
    public async Task<IActionResult> GetControlCommandStatus(string commandId, CancellationToken cancellationToken)
    {
        if (commandId.Length is < 1 or > 64 || commandId.Any(character =>
                !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or ':' or '-')))
            return BadRequest(ApiResponse.Fail("控制命令编号格式无效。"));

        var actor = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub") ?? User.Identity?.Name;
        var canReadOwn = User.HasClaim(GatewayPermissions.PermissionClaim, GatewayPermissions.DataPointWrite);
        var canReadAudit = User.HasClaim(GatewayPermissions.PermissionClaim, GatewayPermissions.ControlAuditRead) ||
                           User.HasClaim(GatewayPermissions.PermissionClaim, GatewayPermissions.SystemAdmin);
        if (!canReadOwn && !canReadAudit)
            return Forbid();

        var audit = await _controlCommandAuditStore.GetForStatusAsync(_gatewayId, commandId, cancellationToken);
        if (audit is null || (!canReadAudit && !string.Equals(audit.Actor, actor, StringComparison.Ordinal)))
            return NotFound(ApiResponse.Fail("未找到该控制命令审计记录。"));

        Response.Headers.CacheControl = "no-store";
        var result = ParseAuditJson(audit.ResultValueJson);
        var evidenceStatus = result is { ValueKind: JsonValueKind.Object } json &&
                             json.TryGetProperty("schemaVersion", out _) && json.TryGetProperty("evidenceStatus", out _)
            ? json.GetProperty("evidenceStatus").GetString() ?? "Complete"
            : audit.ResultValueJson is null ? "Partial" : "Legacy/Partial";
        var response = new ControlCommandStatusResponse(
            audit.CommandId,
            audit.GatewayId ?? _gatewayId,
            audit.DeviceId,
            audit.DataPointId,
            audit.Tag,
            audit.Status,
            new DateTimeOffset(DateTime.SpecifyKind(audit.CreatedAt, DateTimeKind.Utc)),
            new DateTimeOffset(DateTime.SpecifyKind(audit.UpdatedAt, DateTimeKind.Utc)),
            ParseAuditJson(audit.TargetValueJson),
            result,
            evidenceStatus,
            audit.FailureCode,
            audit.FailureMessage);
        return Ok(ApiResponse<ControlCommandStatusResponse>.Ok(response));
    }

    private static JsonElement? ParseAuditJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 64 * 1024)
            return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static DeviceListItem MapToListItem(
        Device d,
        RuntimeDeviceSnapshot? runtimeStatus = null)
    {
        var response = new DeviceListItem
        {
            Id = d.Id,
            ConnectionId = d.ConnectionId,
            Name = d.Name,
            Code = d.Code,
            Description = d.Description,
            Protocol = d.Protocol.ToString(),
            DriverId = d.DriverId,
            ProtocolValue = (int)d.Protocol,
            Address = d.Address,
            Port = d.Port,
            DriverConfigurationJson = RedactDriverConfiguration(d.Connection?.ConfigurationJson),
            ModbusMode = (int)d.ModbusMode,
            ModbusBaudRate = d.ModbusBaudRate,
            ModbusDataBits = d.ModbusDataBits,
            ModbusParity = (int)d.ModbusParity,
            ModbusStopBits = (int)d.ModbusStopBits,
            PollingIntervalMs = d.PollingIntervalMs,
            IsEnabled = d.IsEnabled,
            ReconnectEnabled = d.ReconnectEnabled,
            ReconnectRetryCount = d.ReconnectRetryCount,
            ReconnectRetryDelayMs = d.ReconnectRetryDelayMs,
            ReconnectIntervalMs = d.ReconnectIntervalMs,
            MaxConsecutiveReadFailures = d.MaxConsecutiveReadFailures,
            ReadFailureWindowSize = d.ReadFailureWindowSize,
            ReadFailureRateThresholdPercent = d.ReadFailureRateThresholdPercent,
            DataPointCount = d.DataPoints.Count
        };

        ApplyRuntimeStatus(response, runtimeStatus);
        return response;
    }

    private static DeviceResponse MapToDetail(
        Device d,
        RuntimeDeviceSnapshot? runtimeStatus = null)
    {
        var response = new DeviceResponse
        {
            Id = d.Id,
            ConnectionId = d.ConnectionId,
            Name = d.Name,
            Code = d.Code,
            Description = d.Description,
            Protocol = d.Protocol.ToString(),
            DriverId = d.DriverId,
            ProtocolValue = (int)d.Protocol,
            Address = d.Address,
            Port = d.Port,
            DriverConfigurationJson = RedactDriverConfiguration(d.Connection?.ConfigurationJson),
            ModbusMode = (int)d.ModbusMode,
            ModbusBaudRate = d.ModbusBaudRate,
            ModbusDataBits = d.ModbusDataBits,
            ModbusParity = (int)d.ModbusParity,
            ModbusStopBits = (int)d.ModbusStopBits,
            IsEnabled = d.IsEnabled,
            PollingIntervalMs = d.PollingIntervalMs,
            ReconnectEnabled = d.ReconnectEnabled,
            ReconnectRetryCount = d.ReconnectRetryCount,
            ReconnectRetryDelayMs = d.ReconnectRetryDelayMs,
            ReconnectIntervalMs = d.ReconnectIntervalMs,
            MaxConsecutiveReadFailures = d.MaxConsecutiveReadFailures,
            ReadFailureWindowSize = d.ReadFailureWindowSize,
            ReadFailureRateThresholdPercent = d.ReadFailureRateThresholdPercent,
            DataPointCount = d.DataPoints.Count,
            CreatedAt = d.CreatedAt,
            UpdatedAt = d.UpdatedAt
        };

        ApplyRuntimeStatus(response, runtimeStatus);
        return response;
    }

    private static string RedactDriverConfiguration(string? configurationJson)
    {
        if (string.IsNullOrWhiteSpace(configurationJson)) return "{}";
        try
        {
            var configuration = JsonNode.Parse(configurationJson) as JsonObject;
            if (configuration is null) return "{}";
            foreach (var key in configuration.Select(pair => pair.Key).Where(key =>
                         key.Contains("password", StringComparison.OrdinalIgnoreCase) ||
                         key.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
                         key.Contains("token", StringComparison.OrdinalIgnoreCase)).ToArray())
                configuration[key] = string.Empty;
            return configuration.ToJsonString();
        }
        catch (JsonException)
        {
            return "{}";
        }
    }

    private static void ApplyRuntimeStatus(DeviceListItem target, RuntimeDeviceSnapshot? runtimeStatus)
    {
        if (runtimeStatus == null)
            return;

        target.RuntimeStatus = runtimeStatus.Status;
        target.RuntimeStatusMessage = runtimeStatus.StatusMessage;
        target.LastError = runtimeStatus.LastError;
        target.LastConnectedAt = runtimeStatus.LastConnectedAt;
        target.LastReadAt = runtimeStatus.LastReadAt;
        target.LastFailureAt = runtimeStatus.LastFailureAt;
        target.ConsecutiveReadFailures = runtimeStatus.ConsecutiveReadFailures;
        target.ReadFailureRatePercent = runtimeStatus.ReadFailureRatePercent;
        target.CurrentReconnectRound = runtimeStatus.CurrentReconnectRound;
        target.CurrentReconnectAttempt = runtimeStatus.CurrentReconnectAttempt;
        target.IsConnected = runtimeStatus.IsConnected;
        target.CollectionStopped = runtimeStatus.CollectionStopped;
        target.ProcessingDrained = runtimeStatus.ProcessingDrained;
        target.SessionReleased = runtimeStatus.SessionReleased;
        target.PhysicalConnectionState = runtimeStatus.PhysicalConnectionState.ToString();
        target.ShutdownFailureDetails = runtimeStatus.FailureDetails.ToArray();
        target.TotalProcessingFailures = runtimeStatus.TotalProcessingFailures;
        target.ConsecutiveProcessingFailures = runtimeStatus.ConsecutiveProcessingFailures;
        target.LastProcessingFailure = runtimeStatus.LastProcessingFailure;
        target.RecentProcessingFailures = runtimeStatus.RecentProcessingFailures.ToArray();
    }

    private static string? ValidateModbusSettings(
        CollectionProtocol protocol,
        int mode,
        int baudRate,
        int dataBits,
        int parity,
        int stopBits)
    {
        if (protocol != CollectionProtocol.Modbus)
            return null;
        if (!Enum.IsDefined(typeof(ModbusConnectionMode), mode))
            return "Modbus 通信方式无效";
        if (baudRate is < 50 or > 1_000_000)
            return "RTU 波特率范围须为 50 - 1000000";
        if (dataBits != 8)
            return "Modbus RTU 数据位固定为 8 位";
        if (!Enum.IsDefined(typeof(ModbusParity), parity))
            return "RTU 校验位无效";
        if (stopBits != (int)ModbusStopBits.One && stopBits != (int)ModbusStopBits.Two)
            return "RTU 停止位只能设置为 1 或 2";
        return null;
    }

    private static void ApplyRuntimeStatus(DeviceResponse target, RuntimeDeviceSnapshot? runtimeStatus)
    {
        if (runtimeStatus == null)
            return;

        target.RuntimeStatus = runtimeStatus.Status;
        target.RuntimeStatusMessage = runtimeStatus.StatusMessage;
        target.LastError = runtimeStatus.LastError;
        target.LastConnectedAt = runtimeStatus.LastConnectedAt;
        target.LastReadAt = runtimeStatus.LastReadAt;
        target.LastFailureAt = runtimeStatus.LastFailureAt;
        target.ConsecutiveReadFailures = runtimeStatus.ConsecutiveReadFailures;
        target.ReadFailureRatePercent = runtimeStatus.ReadFailureRatePercent;
        target.CurrentReconnectRound = runtimeStatus.CurrentReconnectRound;
        target.CurrentReconnectAttempt = runtimeStatus.CurrentReconnectAttempt;
        target.IsConnected = runtimeStatus.IsConnected;
        target.CollectionStopped = runtimeStatus.CollectionStopped;
        target.ProcessingDrained = runtimeStatus.ProcessingDrained;
        target.SessionReleased = runtimeStatus.SessionReleased;
        target.PhysicalConnectionState = runtimeStatus.PhysicalConnectionState.ToString();
        target.ShutdownFailureDetails = runtimeStatus.FailureDetails.ToArray();
        target.TotalProcessingFailures = runtimeStatus.TotalProcessingFailures;
        target.ConsecutiveProcessingFailures = runtimeStatus.ConsecutiveProcessingFailures;
        target.LastProcessingFailure = runtimeStatus.LastProcessingFailure;
        target.RecentProcessingFailures = runtimeStatus.RecentProcessingFailures.ToArray();
    }

    private static DataPointResponse MapDataPointToResponse(DataPoint dp, string deviceName)
    {
        return new DataPointResponse
        {
        Id = dp.Id,
        DeviceId = dp.DeviceId,
        DeviceName = deviceName,
        Name = dp.Name,
        Tag = dp.Tag,
        Description = dp.Description,
        Address = dp.Address,
        DataType = dp.DataType.GetLabel(),
        DataTypeValue = (int)dp.DataType,
        Unit = dp.Unit,
        Scale = dp.Scale,
        Offset = dp.Offset,
        IsEnabled = dp.IsEnabled,
        IsControllable = dp.IsControllable,
        ControlPolicyVersion = dp.ControlPolicyVersion,
        ControlMin = dp.ControlMin,
        ControlMax = dp.ControlMax,
        ControlTolerance = dp.ControlTolerance,
        CreatedAt = dp.CreatedAt,
        ModbusSlaveId = dp.ModbusSlaveId,
        ModbusByteOrder = dp.ModbusByteOrder.HasValue ? (byte)dp.ModbusByteOrder.Value : (byte?)null,
        RegisterLength = dp.RegisterLength,
        };
    }

    private static object? ConvertJsonValue(JsonElement value)
    {
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number when value.TryGetInt64(out var intValue) => intValue,
            JsonValueKind.Number when value.TryGetUInt64(out var unsignedValue) => unsignedValue,
            // 保留 JSON 数字原文；直到点位原始类型已知后才解析，避免先转换为 double 损失 64 位精度。
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Null => null,
            _ => throw new InvalidOperationException("控制值必须是数字、字符串或布尔值。")
        };
    }

    private static object? ToExactResponseValue(DataValueType type, object? value) =>
        type is DataValueType.Int64 or DataValueType.UInt64
            ? Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)
            : value;

}
