// 业务说明：本应用模块编排点位模板的定义、应用与维护的业务流程，集中执行规则校验并通过抽象接口调用运行能力。
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Exceptions;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Modbus;
using System.Text.Json;

namespace EdgeGateway.Application.DataPoints.Templates;

/// <summary>数据点模板的保存、查询和套用服务。</summary>
public class DataPointTemplateService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IDataPointTemplateRepository _templates;
    private readonly IDeviceRepository _devices;
    private readonly IDataPointRepository _points;
    private readonly IDataCollectionRuntime _collectionService;

    public DataPointTemplateService(
        IDataPointTemplateRepository templates,
        IDeviceRepository devices,
        IDataPointRepository points,
        IDataCollectionRuntime collectionService)
    {
        _templates = templates;
        _devices = devices;
        _points = points;
        _collectionService = collectionService;
    }

    /// <summary>
    /// 按采集协议读取可复用的点位模板。
    /// </summary>
    public Task<List<DataPointTemplate>> GetAllAsync(CollectionProtocol? protocol = null) => _templates.GetAllAsync(protocol);
    /// <summary>
    /// 按模板编号读取模板及其点位明细。
    /// </summary>
    public Task<DataPointTemplate?> GetByIdAsync(int id) => _templates.GetByIdAsync(id);
    /// <summary>
    /// 按页查询点位模板并应用名称和协议筛选。
    /// </summary>
    public Task<(List<DataPointTemplate> Items, int Total)> GetPagedAsync(int page, int pageSize, string? search = null, CollectionProtocol? protocol = null) =>
        _templates.GetPagedAsync(Math.Max(1, page), Math.Clamp(pageSize, 1, 200), search, protocol);

    /// <summary>
    /// 校验并保存模板基本信息和点位配置变更。
    /// </summary>
    public async Task<DataPointTemplate> UpdateAsync(
        int id, string name, string? description, IReadOnlyList<DataPointTemplateItem> items,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new InvalidOperationException("Template name is required");
        name = name.Trim();
        var template = await _templates.GetByIdAsync(id, cancellationToken)
            ?? throw new GatewayNotFoundException($"Template ID={id} was not found");
        if (await _templates.NameExistsAsync(name, id, cancellationToken))
            throw new GatewayConflictException($"Template '{name}' already exists");

        var normalized = items.Where(item => !string.IsNullOrWhiteSpace(item.TagSuffix)).ToList();
        if (normalized.GroupBy(item => item.TagSuffix.Trim(), StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
            throw new InvalidOperationException("Template contains duplicate Tag suffixes");

        foreach (var item in normalized)
            ValidateTemplateItem(item, template.Protocol);

        template.Name = name.Trim();
        template.Description = description;
        template.PointsJson = JsonSerializer.Serialize(normalized, JsonOptions);
        template.UpdatedAt = DateTime.UtcNow;
        await _templates.UpdateAsync(template, cancellationToken);
        return template;
    }

    /// <summary>
    /// 将设备现有点位整理为可供其他设备复用的模板。
    /// </summary>
    public async Task<DataPointTemplate> CreateFromDeviceAsync(
        int deviceId,
        string name,
        string? description,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new InvalidOperationException("Template name is required");
        name = name.Trim();
        var device = await _devices.GetByIdAsync(deviceId)
            ?? throw new GatewayNotFoundException($"Device ID={deviceId} was not found");

        if (await _templates.NameExistsAsync(name, cancellationToken: cancellationToken))
            throw new GatewayConflictException($"Template '{name}' already exists");

        var items = device.DataPoints.Select(ToTemplateItem).ToList();
        var template = new DataPointTemplate
        {
            Name = name.Trim(),
            Description = description,
            Protocol = device.Protocol,
            PointsJson = JsonSerializer.Serialize(items, JsonOptions)
        };

        await _templates.AddAsync(template, cancellationToken);
        return template;
    }

    /// <summary>
    /// 删除指定点位模板及其关联点位配置。
    /// </summary>
    public async Task DeleteAsync(int id, CancellationToken cancellationToken = default)
    {
        var template = await _templates.GetByIdAsync(id, cancellationToken)
            ?? throw new GatewayNotFoundException($"Template ID={id} was not found");
        await _templates.DeleteAsync(template, cancellationToken);
    }

    /// <summary>
    /// 将模板点位映射到目标设备并返回应用结果。
    /// </summary>
    public async Task<ApplyTemplateResult> ApplyAsync(
        int deviceId,
        int templateId,
        bool overwriteExisting = false,
        CancellationToken cancellationToken = default,
        IDisposable? mutationOperation = null)
    {
        var ownsMutation = mutationOperation is null;
        using var ownedMutation = ownsMutation ? await _collectionService.BeginDeviceMutationAsync(deviceId, cancellationToken) : null;
        var activeMutation = mutationOperation ?? ownedMutation!;
        var device = await _devices.GetByIdAsync(deviceId)
            ?? throw new GatewayNotFoundException($"Device ID={deviceId} was not found");
        var template = await _templates.GetByIdAsync(templateId, cancellationToken)
            ?? throw new GatewayNotFoundException($"Template ID={templateId} was not found");

        if (template.Protocol != device.Protocol)
            throw new InvalidOperationException("Template protocol does not match the target device protocol");

        var items = JsonSerializer.Deserialize<List<DataPointTemplateItem>>(template.PointsJson, JsonOptions)
            ?? [];
        var existingByTag = device.DataPoints.ToDictionary(point => point.Tag, StringComparer.OrdinalIgnoreCase);
        var changes = new List<DataPoint>();
        var created = 0;
        var overwritten = 0;
        var skipped = 0;

        foreach (var item in items)
        {
            ValidateTemplateItem(item, template.Protocol);
            var suffix = item.TagSuffix.Trim();
            if (suffix.Length == 0)
            {
                skipped++;
                continue;
            }

            var tag = $"{device.Code}.{suffix}";
            if (existingByTag.TryGetValue(tag, out var existing))
            {
                if (!overwriteExisting)
                {
                    skipped++;
                    continue;
                }

                ApplyItem(existing, item, tag);
                changes.Add(existing);
                overwritten++;
                continue;
            }

            var point = new DataPoint { DeviceId = deviceId };
            ApplyItem(point, item, tag);
            changes.Add(point);
            existingByTag[tag] = point;
            created++;
        }

        await _points.SaveRangeAsync(changes, cancellationToken);
        if (created > 0 || overwritten > 0)
            await _collectionService.RefreshDeviceDataPointsAsync(deviceId, cancellationToken, activeMutation);

        return new ApplyTemplateResult(created, overwritten, skipped);
    }

    private static DataPointTemplateItem ToTemplateItem(DataPoint point)
    {
        var separator = point.Tag.IndexOf('.', StringComparison.Ordinal);
        var suffix = separator >= 0 && separator + 1 < point.Tag.Length
            ? point.Tag[(separator + 1)..]
            : point.Tag;

        return new DataPointTemplateItem
        {
            Name = point.Name,
            TagSuffix = suffix,
            Description = point.Description,
            Address = point.Address,
            DataType = point.DataType,
            Unit = point.Unit,
            ModbusSlaveId = point.ModbusSlaveId,
            ModbusByteOrder = point.ModbusByteOrder,
            RegisterLength = point.RegisterLength,
            Scale = point.Scale,
            Offset = point.Offset,
            IsEnabled = point.IsEnabled,
            IsControllable = point.IsControllable,
            ControlPolicyConfirmed = point.ControlPolicyConfirmed,
            ControlPolicyVersion = point.ControlPolicyVersion,
            ControlMin = point.ControlMin,
            ControlMax = point.ControlMax,
            ControlTolerance = point.ControlTolerance
        };
    }

    private static void ApplyItem(DataPoint point, DataPointTemplateItem item, string tag)
    {
        point.Name = item.Name;
        point.Tag = tag;
        point.Description = item.Description;
        point.Address = item.Address;
        point.DataType = item.DataType;
        point.Unit = item.Unit;
        point.ModbusSlaveId = item.ModbusSlaveId;
        point.ModbusByteOrder = item.ModbusByteOrder;
        point.RegisterLength = item.RegisterLength;
        point.Scale = item.Scale;
        point.Offset = item.Offset;
        point.IsEnabled = item.IsEnabled;
        point.IsControllable = item.IsControllable;
        point.ControlPolicyConfirmed = item.ControlPolicyConfirmed;
        point.ControlPolicyVersion = item.ControlPolicyVersion;
        point.ControlMin = item.ControlMin;
        point.ControlMax = item.ControlMax;
        point.ControlTolerance = item.ControlTolerance;
    }

    private static void ValidateTemplateItem(DataPointTemplateItem item, CollectionProtocol protocol)
    {
        if (!double.IsFinite(item.Scale) || !double.IsFinite(item.Offset))
            throw new InvalidOperationException("Scale and offset must be finite numbers");
        if (item.RegisterLength is not (1 or 2 or 4))
            throw new InvalidOperationException($"Template point '{item.TagSuffix}' has an invalid register length");
        if (protocol == CollectionProtocol.Modbus)
        {
            var point = new DataPoint();
            ApplyItem(point, item, item.TagSuffix);
            var error = ModbusPointConfiguration.Normalize(point);
            if (error != null) throw new InvalidOperationException(error);
            if (point.IsControllable && point.ControlPolicyConfirmed)
                ControlPolicyValidator.ValidateConfiguration(point);
            item.Address = point.Address;
            item.DataType = point.DataType;
            item.RegisterLength = point.RegisterLength;
            item.ModbusByteOrder = point.ModbusByteOrder;
        }
        else if (item.IsControllable && item.ControlPolicyConfirmed)
        {
            var point = new DataPoint();
            ApplyItem(point, item, item.TagSuffix);
            ControlPolicyValidator.ValidateConfiguration(point);
        }
    }
}
/// <summary>
/// 承载点位模板的定义、应用与维护操作的结果及状态，使调用方能够区分成功、拒绝和可恢复失败。
/// </summary>

public sealed record ApplyTemplateResult(int Created, int Overwritten, int Skipped);
