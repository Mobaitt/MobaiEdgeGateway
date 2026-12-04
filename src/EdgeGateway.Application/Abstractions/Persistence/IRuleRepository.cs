using EdgeGateway.Domain.Rules;

namespace EdgeGateway.Application.Abstractions.Persistence;

public interface IRuleRepository
{
    Task<List<DataPointRule>> GetAllRulesAsync();
    Task<DataPointRule?> GetRuleByIdAsync(int id);
    Task<List<DataPointRule>> GetRulesByDataPointIdAsync(int id);
    Task<List<DataPointRule>> GetRulesByDeviceIdAsync(int id);
    Task<List<DataPointRule>> GetGlobalRulesAsync();
    Task<DataPointRule> CreateRuleAsync(DataPointRule rule);
    Task<DataPointRule> UpdateRuleAsync(DataPointRule rule);
    Task DeleteRuleAsync(int id);
    Task ToggleRuleAsync(int id, bool enabled);
}
