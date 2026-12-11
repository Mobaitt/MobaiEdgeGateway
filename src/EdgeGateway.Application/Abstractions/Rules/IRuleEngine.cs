// 业务说明：本契约模块声明点位数据规则的配置、校验与执行所依赖的接口边界，使应用业务不直接依赖具体协议或存储实现。
using EdgeGateway.Application.Rules.Models;
using EdgeGateway.Application.Collection.Models;

namespace EdgeGateway.Application.Abstractions.Rules;

/// <summary>
/// 规则执行端口，由基础设施规则引擎实现
/// </summary>
public interface IRuleEngine
{
    /// <summary>
    /// 设置跨数据点计算规则读取最新快照的委托。
    /// </summary>
    void SetDataSnapshotGetter(Func<string, object?> getDataSnapshot);

    /// <summary>
    /// 获取指定设备本次读取适用的最短规则超时时间。
    /// </summary>
    Task<int?> GetReadTimeoutMsAsync(int deviceId, IReadOnlyCollection<int> dataPointIds);

    /// <summary>
    /// 对单个数据点执行所有适用的规则
    /// </summary>
    /// <param name="data">原始采集数据</param>
    /// <param name="cancellationToken">取消令牌</param>
    /// <returns>规则执行结果</returns>
    Task<RuleExecutionResult> ExecuteRulesAsync(CollectedData data, CancellationToken cancellationToken = default);

    /// <summary>仅在采样仍是该点位最新事件时提交规则引擎内部状态。</summary>
    async Task<RuleExecutionResult> ExecuteRulesAsync(
        CollectedData data,
        CancellationToken cancellationToken,
        Func<Action, bool> tryCommitSideEffect) =>
        await ExecuteRulesAsync(data, cancellationToken);

    /// <summary>
    /// 批量执行规则
    /// </summary>
    /// <param name="dataList">原始采集数据列表</param>
    /// <param name="cancellationToken">取消令牌</param>
    /// <returns>规则执行结果列表</returns>
    Task<List<RuleExecutionResult>> ExecuteRulesBatchAsync(IEnumerable<CollectedData> dataList, CancellationToken cancellationToken = default);

    /// <summary>
    /// 加载规则到缓存
    /// </summary>
    Task LoadRulesCacheAsync();

    /// <summary>
    /// 主动刷新规则缓存（用于配置变更时）
    /// </summary>
    Task RefreshRulesCacheAsync();

    /// <summary>
    /// 清除指定数据点的规则缓存
    /// </summary>
    void InvalidateDataPointRulesCache(int dataPointId);

    /// <summary>
    /// 清除指定设备的规则缓存
    /// </summary>
    void InvalidateDeviceRulesCache(int deviceId);
}
