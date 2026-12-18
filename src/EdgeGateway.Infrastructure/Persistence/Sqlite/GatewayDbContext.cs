// 业务说明：定义设备、点位、通道、映射、规则和受管网关与 SQLite 表之间的关系及索引约束。
using EdgeGateway.Application.Exceptions;
using EdgeGateway.Domain.Channels;
using EdgeGateway.Domain.Connections;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Gateways;
using EdgeGateway.Domain.Modbus;
using EdgeGateway.Domain.Rules;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EdgeGateway.Infrastructure.Persistence.Sqlite;

/// <summary>
/// 边缘网关数据库上下文（使用SQLite存储设备配置信息）
/// </summary>
public class GatewayDbContext : DbContext
{
    public GatewayDbContext(DbContextOptions<GatewayDbContext> options) : base(options) { }

    /// <summary>设备表</summary>
    public DbSet<Device> Devices => Set<Device>();

    public DbSet<Connection> Connections => Set<Connection>();

    /// <summary>数据点表</summary>
    public DbSet<DataPoint> DataPoints => Set<DataPoint>();

    /// <summary>控制写入和回读结果的持久审计记录。</summary>
    public DbSet<ControlCommandAudit> ControlCommandAudits => Set<ControlCommandAudit>();

    /// <summary>发送通道表</summary>
    public DbSet<Channel> Channels => Set<Channel>();

    /// <summary>通道运行时和可靠队列配置变更的启动恢复记录。</summary>
    public DbSet<ChannelConfigurationOperation> ChannelConfigurationOperations => Set<ChannelConfigurationOperation>();

    /// <summary>通道与数据点映射关系表</summary>
    public DbSet<ChannelDataPointMapping> ChannelDataPointMappings => Set<ChannelDataPointMapping>();

    /// <summary>数据点规则表</summary>
    public DbSet<DataPointRule> DataPointRules => Set<DataPointRule>();

    public DbSet<DataPointTemplate> DataPointTemplates => Set<DataPointTemplate>();

    public DbSet<ManagedGateway> ManagedGateways => Set<ManagedGateway>();

    public DbSet<GatewayUpdateRelease> GatewayUpdateReleases => Set<GatewayUpdateRelease>();

    public DbSet<GatewayUpdateAssignment> GatewayUpdateAssignments => Set<GatewayUpdateAssignment>();

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        try { return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken); }
        catch (Exception ex) when (SqliteFailureClassifier.ContainsSqliteFailure(ex))
        { throw SqliteFailureClassifier.Translate(ex); }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<ManagedGateway>(entity =>
        {
            entity.ToTable("ManagedGateways");
            entity.HasKey(gateway => gateway.GatewayId);
            entity.Property(gateway => gateway.GatewayId).HasMaxLength(128).IsRequired();
            entity.Property(gateway => gateway.Name).HasMaxLength(128).IsRequired();
            entity.Property(gateway => gateway.Version).HasMaxLength(64).IsRequired();
            entity.Property(gateway => gateway.LastHeartbeatAt).IsRequired();
            entity.HasIndex(gateway => gateway.LastHeartbeatAt);
        });

        modelBuilder.Entity<GatewayUpdateRelease>(entity =>
        {
            entity.ToTable("GatewayUpdateReleases");
            entity.HasKey(release => release.ReleaseId);
            entity.Property(release => release.ReleaseId).HasMaxLength(32).IsRequired();
            entity.Property(release => release.Version).HasMaxLength(64).IsRequired();
            entity.Property(release => release.ImageReference).HasMaxLength(512).IsRequired();
            entity.Property(release => release.Digest).HasMaxLength(71).IsRequired();
            entity.Property(release => release.ReleaseNotes).HasMaxLength(1000).IsRequired();
            entity.Property(release => release.CreatedAt).IsRequired();
        });

        modelBuilder.Entity<GatewayUpdateAssignment>(entity =>
        {
            entity.ToTable("GatewayUpdateAssignments");
            entity.HasKey(assignment => assignment.GatewayId);
            entity.Property(assignment => assignment.GatewayId).HasMaxLength(128).IsRequired();
            entity.Property(assignment => assignment.ReleaseId).HasMaxLength(32).IsRequired();
            entity.Property(assignment => assignment.SignedPayloadBase64).IsRequired();
            entity.Property(assignment => assignment.SignatureBase64).IsRequired();
            entity.Property(assignment => assignment.Status).HasMaxLength(32).IsRequired();
            entity.Property(assignment => assignment.StatusMessage).HasMaxLength(500);
            entity.Property(assignment => assignment.UpdatedAt).IsRequired();
            entity.HasIndex(assignment => assignment.ReleaseId);
            entity.HasOne(assignment => assignment.Release)
                .WithMany(release => release.Assignments)
                .HasForeignKey(assignment => assignment.ReleaseId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // ============ 设备表配置 ============
        modelBuilder.Entity<Device>(entity =>
        {
            entity.ToTable("Devices");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(100);
            entity.Property(e => e.Code).IsRequired().HasMaxLength(50);
            entity.Property(e => e.Address).IsRequired().HasMaxLength(200);
            entity.Property(e => e.DriverId).IsRequired().HasMaxLength(100).HasDefaultValue(string.Empty);
            entity.Property(e => e.ModbusMode).HasDefaultValue(ModbusConnectionMode.Tcp);
            entity.Property(e => e.ModbusBaudRate).HasDefaultValue(9600);
            entity.Property(e => e.ModbusDataBits).HasDefaultValue(8);
            entity.Property(e => e.ModbusParity).HasDefaultValue(ModbusParity.None);
            entity.Property(e => e.ModbusStopBits).HasDefaultValue(ModbusStopBits.One);
            entity.HasIndex(e => e.Code).IsUnique();
            entity.HasIndex(e => e.ConnectionId);

            entity.HasOne(e => e.Connection)
                .WithMany(c => c.Devices)
                .HasForeignKey(e => e.ConnectionId)
                .OnDelete(DeleteBehavior.Restrict);

            // 一个设备有多个数据点
            entity.HasMany(e => e.DataPoints)
                  .WithOne(dp => dp.Device)
                  .HasForeignKey(dp => dp.DeviceId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Connection>(entity =>
        {
            entity.ToTable("Connections");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(150);
            entity.Property(e => e.Address).IsRequired().HasMaxLength(200);
            entity.Property(e => e.DriverId).IsRequired().HasMaxLength(100).HasDefaultValue(string.Empty);
            entity.Property(e => e.TimeoutMs).HasDefaultValue(5000);
            entity.Property(e => e.ConfigurationVersion).HasDefaultValue(1);
            entity.Property(e => e.ConfigurationJson).IsRequired().HasDefaultValue("{}");
            entity.Property(e => e.ModbusBaudRate).HasDefaultValue(9600);
            entity.Property(e => e.ModbusDataBits).HasDefaultValue(8);
            entity.Property(e => e.ModbusParity).HasDefaultValue(ModbusParity.None);
            entity.Property(e => e.ModbusStopBits).HasDefaultValue(ModbusStopBits.One);
        });

        // ============ 数据点表配置 ============
        modelBuilder.Entity<DataPoint>(entity =>
        {
            entity.ToTable("DataPoints");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(100);
            entity.Property(e => e.Tag).IsRequired().HasMaxLength(200);
            entity.Property(e => e.Address).IsRequired().HasMaxLength(200);

            entity.Property(e => e.Scale).HasDefaultValue(1d).HasSentinel(1d);
            entity.Property(e => e.Offset).HasDefaultValue(0d);
            entity.Property(e => e.ControlPolicyVersion).HasDefaultValue(0);
            entity.Property(e => e.ControlMin).HasColumnType("TEXT");
            entity.Property(e => e.ControlMax).HasColumnType("TEXT");
            entity.Property(e => e.ControlTolerance).HasColumnType("TEXT");

            // Tag 全局唯一
            entity.HasIndex(e => e.Tag).IsUnique();

            // 数据点与通道映射：一个数据点对应多条映射记录
            entity.HasMany(e => e.ChannelMappings)
                  .WithOne(m => m.DataPoint)
                  .HasForeignKey(m => m.DataPointId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ControlCommandAudit>(entity =>
        {
            entity.ToTable("ControlCommandAudits");
            entity.HasKey(audit => audit.CommandId);
            entity.Property(audit => audit.CommandId).HasMaxLength(64).IsRequired();
            entity.Property(audit => audit.GatewayId).HasMaxLength(128);
            entity.Property(audit => audit.Tag).HasMaxLength(200).IsRequired();
            entity.Property(audit => audit.Actor).HasMaxLength(256).IsRequired();
            entity.Property(audit => audit.RequestFingerprint).HasMaxLength(64).IsRequired();
            entity.Property(audit => audit.TargetFingerprint).HasMaxLength(64);
            entity.Property(audit => audit.Status).HasMaxLength(16).IsRequired();
            entity.Property(audit => audit.FailureCode).HasMaxLength(64);
            entity.Property(audit => audit.FailureMessage).HasMaxLength(500);
            entity.HasIndex(audit => audit.CreatedAt);
            entity.HasIndex(audit => new { audit.DeviceId, audit.DataPointId, audit.CreatedAt });
            entity.HasIndex(audit => new { audit.GatewayId, audit.CreatedAt });
        });

        // ============ 通道表配置 ============
        modelBuilder.Entity<Channel>(entity =>
        {
            entity.ToTable("Channels");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(100);
            entity.Property(e => e.Code).IsRequired().HasMaxLength(50);
            entity.Property(e => e.Endpoint).IsRequired().HasMaxLength(500);
            entity.Property(e => e.SendIntervalMs).HasDefaultValue(0);
            entity.Property(e => e.HttpAllowAnonymous).HasDefaultValue(false);
            entity.Property(e => e.SendTimeoutMs).HasDefaultValue(5000);
            entity.Property(e => e.EnableOfflineStorage).HasDefaultValue(false);
            entity.Property(e => e.MaxRetries).HasDefaultValue(10);
            entity.HasIndex(e => e.Code).IsUnique();

            // 通道与数据点映射：一个通道对应多条映射记录
            entity.HasMany(e => e.DataPointMappings)
                  .WithOne(m => m.Channel)
                  .HasForeignKey(m => m.ChannelId)
                  .OnDelete(DeleteBehavior.Cascade);

        });

        modelBuilder.Entity<ChannelConfigurationOperation>(entity =>
        {
            entity.ToTable("ChannelConfigurationOperations");
            entity.HasKey(operation => operation.OperationId);
            entity.Property(operation => operation.OperationId).HasMaxLength(32).IsRequired();
            entity.Property(operation => operation.OperationType).HasMaxLength(16).IsRequired();
            entity.Property(operation => operation.OldFingerprint).HasMaxLength(64);
            entity.Property(operation => operation.NewFingerprint).HasMaxLength(64);
            entity.Property(operation => operation.TargetRevision).HasDefaultValue(0L);
            entity.Property(operation => operation.Status).HasMaxLength(24).IsRequired();
            entity.Property(operation => operation.LastFailure).HasMaxLength(500);
            entity.HasIndex(operation => new { operation.Status, operation.CreatedAt });
            entity.HasIndex(operation => operation.ChannelId);
        });

        // ============ 映射关系表配置 ============
        modelBuilder.Entity<ChannelDataPointMapping>(entity =>
        {
            entity.ToTable("ChannelDataPointMappings");
            entity.Property(e => e.DataPointId).IsRequired();
            entity.HasKey(e => e.Id);
            entity.Property(e => e.DataPointTag).HasMaxLength(200);
            entity.Property(e => e.DataPointName).HasMaxLength(100);

            entity.HasIndex(e => new { e.ChannelId, e.DataPointId }).IsUnique();
        });

        // ============ 数据点规则表配置 ============
        modelBuilder.Entity<DataPointRule>(entity =>
        {
            entity.ToTable("DataPointRules");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(100);
            entity.Property(e => e.RuleConfig).IsRequired();
            entity.Property(e => e.DataPointIdsJson).HasColumnName("DataPointIdsJson").HasMaxLength(500);

            // 外键关系 - 注意：DataPointIdsJson 存储多个 ID，不再使用外键约束
            // entity.HasOne(r => r.DataPoint)
            //       .WithMany()
            //       .HasForeignKey(r => r.DataPointId)
            //       .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(r => r.Device)
                  .WithMany()
                  .HasForeignKey(r => r.DeviceId)
                  .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<DataPointTemplate>(entity =>
        {
            entity.ToTable("DataPointTemplates");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(100);
            entity.Property(e => e.Description).HasMaxLength(500);
            entity.Property(e => e.PointsJson).IsRequired();
            entity.HasIndex(e => e.Name).IsUnique();
        });

        // ============ 种子数据（测试用）============
        // SeedTestData(modelBuilder);
    }
}
