// 业务说明：本应用模块编排点位数据规则的配置、校验与执行的业务流程，集中执行规则校验并通过抽象接口调用运行能力。
using EdgeGateway.Application.Collection.Models;

namespace EdgeGateway.Application.Rules.Models;

/// <summary>
/// 规则执行结果
/// </summary>
public class RuleExecutionResult
{
    /// <summary>
    /// 是否通过规则检验
    /// </summary>
    public bool Success { get; set; } = true;

    /// <summary>
    /// 处理后的值（可能经过转换）
    /// </summary>
    public object? Value { get; set; }

    /// <summary>
    /// 数据质量（规则失败时可能设置为 Bad）
    /// </summary>
    public DataQuality Quality { get; set; } = DataQuality.Good;

    /// <summary>
    /// 失败消息
    /// </summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// 触发的规则列表
    /// </summary>
    public List<string> TriggeredRules { get; set; } = new();

    /// <summary>
    /// 是否应该拒绝此数据（OnFailure = Reject）
    /// </summary>
    public bool ShouldReject { get; set; }

    /// <summary>
    /// 创建成功结果
    /// </summary>
    public static RuleExecutionResult Ok(object? value, List<string>? triggeredRules = null)
    {
        return new RuleExecutionResult
        {
            Success = true,
            Value = value,
            TriggeredRules = triggeredRules ?? new List<string>()
        };
    }

    /// <summary>
    /// 创建失败结果
    /// </summary>
    public static RuleExecutionResult Fail(
        string errorMessage,
        bool shouldReject = false,
        object? defaultValue = null,
        DataQuality quality = DataQuality.Bad)
    {
        return new RuleExecutionResult
        {
            Success = false,
            ErrorMessage = errorMessage,
            ShouldReject = shouldReject,
            Value = defaultValue,
            Quality = quality
        };
    }
}
