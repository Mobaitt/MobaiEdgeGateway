// 业务说明：本测试模块围绕Modbus 点位地址、寄存器读写与设备连接验证正常流程、异常处理和生命周期边界，确保问题能以自动化场景稳定复现。
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace EdgeGateway.Tests;
/// <summary>
/// 验证Modbus 点位地址、寄存器读写与设备连接的关键业务行为，重点覆盖输入边界、失败恢复和并发时的结果一致性。
/// </summary>

public class ModbusBitAddressMigrationTests
{
    [Fact]
    public async Task IgnoredLegacyCoilBitDoesNotChangeCoilAddress()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var point = await context.AddPointAsync();
        point.Device!.Protocol = CollectionProtocol.Modbus;
        point.Address = "00005";
        point.DataType = DataValueType.Bool;
        await context.Db.SaveChangesAsync();
        await context.Db.Database.ExecuteSqlRawAsync("ALTER TABLE DataPoints ADD COLUMN ModbusBitIndex INTEGER DEFAULT 8");
        await ModbusBitAddressMigration.ApplyAsync(context.Db);
        context.Db.ChangeTracker.Clear();
        Assert.Equal("00005", (await context.Db.DataPoints.SingleAsync()).Address);
    }

    [Fact]
    public async Task MergesBitsAndTemplatesAndCanUpgradePreFunctionCodeSchema()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var point = await context.AddPointAsync();
        point.Device!.Protocol = CollectionProtocol.Modbus;
        point.Address = "4";
        point.DataType = DataValueType.Bool;
        context.Db.DataPointTemplates.Add(new DataPointTemplate {
            Name = "Legacy bits", Protocol = CollectionProtocol.Modbus,
            PointsJson = "[{\"address\":\"4\",\"modbusFunctionCode\":3,\"modbusBitIndex\":15}]"
        });
        await context.Db.SaveChangesAsync();
        await context.Db.Database.ExecuteSqlRawAsync("ALTER TABLE DataPoints ADD COLUMN ModbusFunctionCode INTEGER DEFAULT 3; ALTER TABLE DataPoints ADD COLUMN ModbusBitIndex INTEGER;");
        await context.Db.Database.ExecuteSqlInterpolatedAsync($"UPDATE DataPoints SET ModbusBitIndex = 0 WHERE Id = {point.Id}");
        await ModbusAddressMigration.ApplyAsync(context.Db);
        await ModbusBitAddressMigration.ApplyAsync(context.Db);
        await ModbusBitAddressMigration.ApplyAsync(context.Db);
        context.Db.ChangeTracker.Clear();
        Assert.Equal("40005.0", (await context.Db.DataPoints.SingleAsync()).Address);
        var json = (await context.Db.DataPointTemplates.SingleAsync()).PointsJson;
        Assert.Contains("40005.15", json);
        Assert.DoesNotContain("modbusBitIndex", json);
        Assert.DoesNotContain("modbusFunctionCode", json);
        await context.Db.Database.OpenConnectionAsync();
        await using var command = context.Db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('DataPoints') WHERE name IN ('ModbusBitIndex','ModbusFunctionCode')";
        Assert.Equal(0L, await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task ConflictingSuffixRollsBackWithoutDroppingColumn()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var point = await context.AddPointAsync();
        point.Device!.Protocol = CollectionProtocol.Modbus;
        point.Address = "40001.4";
        await context.Db.SaveChangesAsync();
        await context.Db.Database.ExecuteSqlRawAsync("ALTER TABLE DataPoints ADD COLUMN ModbusBitIndex INTEGER DEFAULT 5");
        await Assert.ThrowsAsync<FormatException>(() => ModbusBitAddressMigration.ApplyAsync(context.Db));
        await context.Db.Database.ExecuteSqlRawAsync("UPDATE DataPoints SET ModbusBitIndex = 4");
        await ModbusBitAddressMigration.ApplyAsync(context.Db);
        context.Db.ChangeTracker.Clear();
        Assert.Equal("40001.4", (await context.Db.DataPoints.SingleAsync()).Address);
    }
}
