// 业务说明：本应用模块编排点位数据规则的配置、校验与执行的业务流程，集中执行规则校验并通过抽象接口调用运行能力。
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Abstractions.Rules;
using EdgeGateway.Domain.Rules;
using System.Text.Json;

namespace EdgeGateway.Application.Rules;
/// <summary>
/// 编排点位数据规则的配置、校验与执行的业务操作，保证校验、状态变更及外部调用按既定顺序完成。
/// </summary>

public class RuleManagementService(IRuleRepository repository, IRuleEngine engine)
{
    /// <summary>
    /// 读取系统中配置的全部数据处理规则。
    /// </summary>
    public Task<List<DataPointRule>> GetAllRulesAsync() => repository.GetAllRulesAsync();
    /// <summary>
    /// 按规则编号读取规则配置。
    /// </summary>
    public Task<DataPointRule?> GetRuleByIdAsync(int id) => repository.GetRuleByIdAsync(id);
    /// <summary>
    /// 查询绑定到指定点位的处理规则。
    /// </summary>
    public Task<List<DataPointRule>> GetRulesByDataPointIdAsync(int id) => repository.GetRulesByDataPointIdAsync(id);
    /// <summary>
    /// 查询适用于指定设备的处理规则。
    /// </summary>
    public Task<List<DataPointRule>> GetRulesByDeviceIdAsync(int id) => repository.GetRulesByDeviceIdAsync(id);
    /// <summary>
    /// 读取作用于全网关的全局处理规则。
    /// </summary>
    public Task<List<DataPointRule>> GetGlobalRulesAsync() => repository.GetGlobalRulesAsync();
    /// <summary>
    /// 校验并创建新的数据处理规则。
    /// </summary>
    public async Task<DataPointRule> CreateRuleAsync(DataPointRule rule)
    {
        Validate(rule);
        var saved = await repository.CreateRuleAsync(rule);
        await engine.RefreshRulesCacheAsync();
        return saved;
    }
    /// <summary>
    /// 校验并保存已有数据处理规则的变更。
    /// </summary>
    public async Task<DataPointRule> UpdateRuleAsync(DataPointRule rule)
    {
        Validate(rule);
        var saved = await repository.UpdateRuleAsync(rule);
        await engine.RefreshRulesCacheAsync();
        return saved;
    }
    /// <summary>
    /// 删除指定数据处理规则。
    /// </summary>
    public async Task DeleteRuleAsync(int id)
    {
        await repository.DeleteRuleAsync(id);
        await engine.RefreshRulesCacheAsync();
    }
    /// <summary>
    /// 启用或停用指定数据处理规则。
    /// </summary>
    public async Task ToggleRuleAsync(int id, bool enabled)
    {
        await repository.ToggleRuleAsync(id, enabled);
        await engine.RefreshRulesCacheAsync();
    }
    private static void Validate(DataPointRule rule)
    {
        try { using var document = JsonDocument.Parse(rule.RuleConfig); }
        catch (JsonException ex) { throw new ArgumentException("RuleConfig 必须为有效 JSON", ex); }
    }
}
