// 业务说明：本 Web API 模块处理点位数据规则的配置、校验与执行的 HTTP 边界，校验请求和访问权限后调用应用业务并返回稳定契约。
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Rules;

namespace EdgeGateway.WebApi.Contracts.Rules;

/// <summary>
/// 规则响应 DTO
/// </summary>
public class RuleResponse
{
    /// <summary>规则 ID</summary>
    public int Id { get; set; }

    /// <summary>所属数据点 ID 列表</summary>
    public List<int> DataPointIds { get; set; } = new();

    /// <summary>数据点名称列表（格式："设备名。数据点名"）</summary>
    public List<string> DataPointNames { get; set; } = new();

    /// <summary>所属设备 ID</summary>
    public int? DeviceId { get; set; }

    /// <summary>设备名称</summary>
    public string? DeviceName { get; set; }

    /// <summary>规则名称</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>规则描述</summary>
    public string? Description { get; set; }

    /// <summary>规则类型</summary>
    public RuleType RuleType { get; set; }

    /// <summary>是否启用</summary>
    public bool IsEnabled { get; set; }

    /// <summary>规则优先级</summary>
    public int Priority { get; set; }

    /// <summary>规则配置（JSON 格式）</summary>
    public string RuleConfig { get; set; } = "{}";

    /// <summary>失败处理方式</summary>
    public FailureAction OnFailure { get; set; }

    /// <summary>默认值</summary>
    public object? DefaultValue { get; set; }

    /// <summary>创建时间</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>最后更新时间</summary>
    public DateTime UpdatedAt { get; set; }

    /// <summary>
    /// 将数据处理规则领域对象映射为管理 API 返回模型。
    /// </summary>
    public static RuleResponse FromEntity(DataPointRule rule)
    {
        return new RuleResponse
        {
            Id = rule.Id,
            DataPointIds = rule.DataPointIds,
            DataPointNames = rule.DataPointDisplayNames.Count > 0
                ? rule.DataPointDisplayNames
                : rule.DataPointIds.Select(id =>
                    rule.Device?.Name != null ? $"{rule.Device.Name}.数据点{id}" : $"数据点{id}"
                ).ToList(),
            DeviceId = rule.DeviceId,
            DeviceName = rule.Device?.Name,
            Name = rule.Name,
            Description = rule.Description,
            RuleType = rule.RuleType,
            IsEnabled = rule.IsEnabled,
            Priority = rule.Priority,
            RuleConfig = rule.RuleConfig,
            OnFailure = rule.OnFailure,
            DefaultValue = rule.DefaultValueJson != null ? System.Text.Json.JsonSerializer.Deserialize<object>(rule.DefaultValueJson) : null,
            CreatedAt = rule.CreatedAt,
            UpdatedAt = rule.UpdatedAt
        };
    }
}

/// <summary>
/// 规则执行结果响应
/// </summary>
public class RuleExecutionResultResponse
{
    /// <summary>是否成功</summary>
    public bool Success { get; set; }

    /// <summary>处理后的值</summary>
    public object? Value { get; set; }

    /// <summary>数据质量</summary>
    public DataQuality Quality { get; set; }

    /// <summary>错误消息</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>触发的规则列表</summary>
    public List<string> TriggeredRules { get; set; } = new();

    /// <summary>是否拒绝</summary>
    public bool ShouldReject { get; set; }
}
