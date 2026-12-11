// 业务说明：检查网关 SQLite 配置库能否正常读取，用于区分进程存活与服务已就绪。
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace EdgeGateway.WebApi.Health;

/// <summary>负责网关配置和遥测队列持久化相关能力，并保持网关内部接口和领域语义一致。 原有设计说明：Checks that the gateway database can accept a connection.</summary>
public sealed class DatabaseReadinessHealthCheck(
    IDbContextFactory<GatewayDbContext> dbContextFactory) : IHealthCheck
{
    /// <summary>
    /// 检查配置数据库是否可连接并满足服务就绪条件。
    /// </summary>
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var canConnect = await dbContext.Database.CanConnectAsync(cancellationToken);

        return canConnect
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy("Database is unavailable.");
    }
}
