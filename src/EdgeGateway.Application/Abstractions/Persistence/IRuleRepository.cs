// 业务说明：本契约模块声明点位数据规则的配置、校验与执行所依赖的接口边界，使应用业务不直接依赖具体协议或存储实现。
using EdgeGateway.Domain.Rules;

namespace EdgeGateway.Application.Abstractions.Persistence;
/// <summary>
/// 实现点位数据规则的配置、校验与执行的持久化查询与更新，供应用层按业务边界访问数据。
/// </summary>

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
