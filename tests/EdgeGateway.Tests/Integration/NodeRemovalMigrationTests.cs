// 业务说明：本测试模块围绕网关业务规则、异常处理与运行生命周期验证正常流程、异常处理和生命周期边界，确保问题能以自动化场景稳定复现。
using EdgeGateway.Host;
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using EdgeGateway.Domain.Channels;
using EdgeGateway.Domain.DataPoints;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace EdgeGateway.Tests;
/// <summary>
/// 验证网关业务规则、异常处理与运行生命周期的关键业务行为，重点覆盖输入边界、失败恢复和并发时的结果一致性。
/// </summary>

public class NodeRemovalMigrationTests
{
    [Fact]
    public async Task StartupSeedsNormalPointsAndResolvesCollectionAndMappingServices()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        await context.Services.InitializeDatabaseAsync();
        var devices = (await context.Management.GetAllDevicesAsync()).ToList();
        Assert.NotEmpty(devices);
        Assert.All(devices, device => Assert.NotEmpty(device.DataPoints));
        var channels = (await context.Management.GetAllChannelsAsync()).ToList();
        Assert.Equal(2, channels.Count);
        foreach (var channel in channels)
        {
            var mappings = (await context.Management.GetChannelMappingsAsync(channel.Id)).ToList();
            Assert.NotEmpty(mappings);
            Assert.All(mappings, mapping => Assert.NotNull(mapping.DataPoint));
        }
        Assert.NotNull(context.Collection);
    }

    [Fact]
    public async Task FileUpgradeCreatesReadableBackupBeforeRemovingTable()
    {
        var path = Path.Combine(Path.GetTempPath(), $"gateway-removal-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<GatewayDbContext>()
            .UseSqlite(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()).Options;
        try
        {
            await using var db = new GatewayDbContext(options);
            await db.Database.EnsureCreatedAsync();
            await db.Database.ExecuteSqlRawAsync("CREATE TABLE VirtualDataPoints (Id INTEGER PRIMARY KEY); INSERT INTO VirtualDataPoints VALUES (123);");
            await LegacyVirtualNodeMigration.ApplyAsync(db);
            var backup = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".before-node-removal-*.bak"));
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backup, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Id FROM VirtualDataPoints";
            Assert.Equal(123L, command.ExecuteScalar());
            await LegacyVirtualNodeMigration.ApplyAsync(db);
            Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".before-node-removal-*.bak"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var file in Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + "*"))
                File.Delete(file);
        }
    }

    [Fact]
    public async Task UpgradeRemovesLegacyNodesAndPreservesNormalMappingsAndCascade()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var point = await context.AddPointAsync();
        var channel = new Channel { Code = "normal", Name = "Normal" };
        context.Db.Channels.Add(channel);
        await context.Db.SaveChangesAsync();
        await context.Db.Database.ExecuteSqlRawAsync("""
            DROP TABLE ChannelDataPointMappings;
            CREATE TABLE VirtualDataPoints (Id INTEGER PRIMARY KEY, DeviceId INTEGER NOT NULL REFERENCES Devices(Id));
            CREATE TABLE ChannelDataPointMappings (
                Id INTEGER PRIMARY KEY AUTOINCREMENT, ChannelId INTEGER NOT NULL REFERENCES Channels(Id),
                DataPointId INTEGER NULL REFERENCES DataPoints(Id),
                VirtualDataPointId INTEGER NULL REFERENCES VirtualDataPoints(Id),
                DataPointTag TEXT NULL, DataPointName TEXT NULL, IsEnabled INTEGER NOT NULL, CreatedAt TEXT NOT NULL,
                CHECK(DataPointId IS NOT NULL OR VirtualDataPointId IS NOT NULL)
            );
            """);
        await context.Db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO VirtualDataPoints (Id, DeviceId) VALUES (1, {point.DeviceId})");
        await context.Db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO ChannelDataPointMappings (Id, ChannelId, DataPointId, DataPointTag, IsEnabled, CreatedAt) VALUES (10, {channel.Id}, {point.Id}, {point.Tag}, 1, {"2026-12-04"})");
        await context.Db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO ChannelDataPointMappings (Id, ChannelId, VirtualDataPointId, IsEnabled, CreatedAt) VALUES (11, {channel.Id}, 1, 1, {"2026-12-04"})");

        await LegacyVirtualNodeMigration.ApplyAsync(context.Db);
        await LegacyVirtualNodeMigration.ApplyAsync(context.Db);
        context.Db.ChangeTracker.Clear();
        var mapping = await context.Db.ChannelDataPointMappings.Include(m => m.DataPoint).SingleAsync();
        Assert.Equal(10, mapping.Id);
        Assert.Equal(point.Id, mapping.DataPointId);
        Assert.Equal(point.Tag, mapping.DataPointTag);
        Assert.True(mapping.IsEnabled);
        Assert.NotNull(mapping.DataPoint);
        Assert.Equal(1, await context.Db.Channels.CountAsync());
        await context.Db.Database.OpenConnectionAsync();
        await using (var command = context.Db.Database.GetDbConnection().CreateCommand())
        {
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name='VirtualDataPoints'";
            Assert.Equal(0L, await command.ExecuteScalarAsync());
            command.CommandText = "PRAGMA foreign_key_check";
            await using var reader = await command.ExecuteReaderAsync();
            Assert.False(await reader.ReadAsync());
        }
        context.Db.Channels.Remove(await context.Db.Channels.SingleAsync());
        await context.Db.SaveChangesAsync();
        Assert.Empty(await context.Db.ChannelDataPointMappings.ToListAsync());
    }

    [Fact]
    public async Task FreshSchemaHasOnlyNormalPointMapping()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        await LegacyVirtualNodeMigration.ApplyAsync(context.Db);
        Assert.DoesNotContain(context.Db.Model.GetEntityTypes(), type => type.Name.Contains("Virtual"));
        var mapping = context.Db.Model.FindEntityType(typeof(ChannelDataPointMapping))!;
        Assert.Null(mapping.FindProperty("VirtualDataPointId"));
        Assert.False(mapping.FindProperty("DataPointId")!.IsNullable);
        Assert.Null(mapping.FindProperty("ChannelId1"));
    }
}
