using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Abstractions.Rules;
using EdgeGateway.Domain.Rules;
using System.Text.Json;

namespace EdgeGateway.Application.Rules;

public class RuleManagementService(IRuleRepository repository, IRuleEngine engine)
{
    public Task<List<DataPointRule>> GetAllRulesAsync() => repository.GetAllRulesAsync();
    public Task<DataPointRule?> GetRuleByIdAsync(int id) => repository.GetRuleByIdAsync(id);
    public Task<List<DataPointRule>> GetRulesByDataPointIdAsync(int id) => repository.GetRulesByDataPointIdAsync(id);
    public Task<List<DataPointRule>> GetRulesByDeviceIdAsync(int id) => repository.GetRulesByDeviceIdAsync(id);
    public Task<List<DataPointRule>> GetGlobalRulesAsync() => repository.GetGlobalRulesAsync();
    public async Task<DataPointRule> CreateRuleAsync(DataPointRule rule)
    {
        Validate(rule);
        var saved = await repository.CreateRuleAsync(rule);
        await engine.RefreshRulesCacheAsync();
        return saved;
    }
    public async Task<DataPointRule> UpdateRuleAsync(DataPointRule rule)
    {
        Validate(rule);
        var saved = await repository.UpdateRuleAsync(rule);
        await engine.RefreshRulesCacheAsync();
        return saved;
    }
    public async Task DeleteRuleAsync(int id)
    {
        await repository.DeleteRuleAsync(id);
        await engine.RefreshRulesCacheAsync();
    }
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
