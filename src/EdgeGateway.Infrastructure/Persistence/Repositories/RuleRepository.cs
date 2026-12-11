// 业务说明：本持久化模块将点位数据规则的配置、校验与执行映射到 SQLite 数据，负责查询、事务、迁移或恢复，不改变领域业务语义。
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Exceptions;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Rules;
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EdgeGateway.Infrastructure.Persistence.Repositories;

/// <summary>
/// 规则管理服务 - 负责数据点规则的 CRUD 和刷新缓存
/// </summary>
public class RuleRepository : IRuleRepository
{
    private readonly IDbContextFactory<GatewayDbContext> _dbContextFactory;

    public RuleRepository(
        IDbContextFactory<GatewayDbContext> dbContextFactory)
    {
        _dbContextFactory = dbContextFactory;
    }

    /// <summary>
    /// 获取所有规则
    /// </summary>
    public async Task<List<DataPointRule>> GetAllRulesAsync()
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync();
        var rules = await context.DataPointRules
            .Include(r => r.DataPoint)
            .Include(r => r.Device)
            .OrderBy(r => r.Priority)
            .ToListAsync();
        return await AttachDataPointDisplayNamesAsync(context, rules);
    }

    /// <summary>
    /// 根据 ID 获取规则
    /// </summary>
    public async Task<DataPointRule?> GetRuleByIdAsync(int id)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync();
        var rule = await context.DataPointRules
            .Include(r => r.DataPoint)
            .Include(r => r.Device)
            .FirstOrDefaultAsync(r => r.Id == id);
        if (rule == null) return null;
        await AttachDataPointDisplayNamesAsync(context, [rule]);
        return rule;
    }

    /// <summary>
    /// 获取指定数据点的所有规则
    /// </summary>
    public async Task<List<DataPointRule>> GetRulesByDataPointIdAsync(int dataPointId)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync();
        // DataPointIds 是基于 JSON 列的 NotMapped 属性，不能下推到 EF 查询中。
        // 先筛出有绑定数据点的规则，再在内存中按反序列化后的 ID 列表过滤。
        var rules = await context.DataPointRules
            .Include(r => r.Device)
            .Where(r => r.DataPointIdsJson != null)
            .ToListAsync();

        return await AttachDataPointDisplayNamesAsync(context, rules
            .Where(r => r.DataPointIds.Contains(dataPointId))
            .OrderBy(r => r.Priority)
            .ToList());
    }

    /// <summary>
    /// 获取指定设备的所有规则
    /// </summary>
    public async Task<List<DataPointRule>> GetRulesByDeviceIdAsync(int deviceId)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync();
        var rules = await context.DataPointRules
            .Include(r => r.Device)
            .Where(r => r.DeviceId == deviceId)
            .OrderBy(r => r.Priority)
            .ToListAsync();
        return await AttachDataPointDisplayNamesAsync(context, rules);
    }

    /// <summary>
    /// 获取全局规则
    /// </summary>
    public async Task<List<DataPointRule>> GetGlobalRulesAsync()
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync();
        // DataPointIds 是 NotMapped 属性，必须在加载实体后判断是否为空。
        var rules = await context.DataPointRules
            .ToListAsync();

        return await AttachDataPointDisplayNamesAsync(context, rules
            .Where(r => r.DataPointIds.Count == 0 && r.DeviceId == null)
            .OrderBy(r => r.Priority)
            .ToList());
    }

    private static async Task<List<DataPointRule>> AttachDataPointDisplayNamesAsync(
        GatewayDbContext context,
        List<DataPointRule> rules)
    {
        var ids = rules.SelectMany(rule => rule.DataPointIds).Distinct().ToList();
        if (ids.Count == 0)
            return rules;

        var points = await context.DataPoints
            .Include(point => point.Device)
            .Where(point => ids.Contains(point.Id))
            .ToListAsync();
        var pointById = points.ToDictionary(point => point.Id);

        foreach (var rule in rules)
        {
            rule.DataPointDisplayNames = rule.DataPointIds
                .Select(id => pointById.TryGetValue(id, out var point)
                    ? point.Device != null ? $"{point.Device.Name}.{point.Name}" : point.Name
                    : $"数据点 #{id}")
                .ToList();
        }

        return rules;
    }

    /// <summary>
    /// 创建规则
    /// </summary>
    public async Task<DataPointRule> CreateRuleAsync(DataPointRule rule)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync();

        rule.CreatedAt = DateTime.UtcNow;
        rule.UpdatedAt = DateTime.UtcNow;


        context.DataPointRules.Add(rule);
        await context.SaveChangesAsync();


        return rule;
    }

    /// <summary>
    /// 更新规则
    /// </summary>
    public async Task<DataPointRule> UpdateRuleAsync(DataPointRule rule)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync();

        var existing = await context.DataPointRules.FindAsync(rule.Id);
        if (existing == null)
            throw new EdgeGateway.Application.Exceptions.GatewayNotFoundException($"规则 ID={rule.Id} 不存在");



        existing.Name = rule.Name;
        existing.Description = rule.Description;
        existing.RuleType = rule.RuleType;
        existing.IsEnabled = rule.IsEnabled;
        existing.Priority = rule.Priority;
        existing.RuleConfig = rule.RuleConfig;
        existing.OnFailure = rule.OnFailure;
        existing.DefaultValueJson = rule.DefaultValueJson;
        existing.DataPointIds = rule.DataPointIds;
        existing.DeviceId = rule.DeviceId;
        existing.UpdatedAt = DateTime.UtcNow;

        await context.SaveChangesAsync();


        return existing;
    }

    /// <summary>
    /// 删除规则
    /// </summary>
    public async Task DeleteRuleAsync(int id)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync();

        var rule = await context.DataPointRules.FindAsync(id);
        if (rule == null)
            throw new EdgeGateway.Application.Exceptions.GatewayNotFoundException($"规则 ID={id} 不存在");

        context.DataPointRules.Remove(rule);
        await context.SaveChangesAsync();


    }

    /// <summary>
    /// 启用/禁用规则
    /// </summary>
    public async Task ToggleRuleAsync(int id, bool isEnabled)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync();

        var rule = await context.DataPointRules.FindAsync(id);
        if (rule == null)
            throw new EdgeGateway.Application.Exceptions.GatewayNotFoundException($"规则 ID={id} 不存在");

        rule.IsEnabled = isEnabled;
        rule.UpdatedAt = DateTime.UtcNow;

        await context.SaveChangesAsync();


    }
}
