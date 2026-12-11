// 业务说明：本测试模块围绕网关业务规则、异常处理与运行生命周期验证正常流程、异常处理和生命周期边界，确保问题能以自动化场景稳定复现。
using EdgeGateway.Host;
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Modbus;
using EdgeGateway.Domain.Rules;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace EdgeGateway.Tests;
/// <summary>
/// 验证网关业务规则、异常处理与运行生命周期的关键业务行为，重点覆盖输入边界、失败恢复和并发时的结果一致性。
/// </summary>

public class PointParsingTests
{
    [Fact]
    public async Task ZeroScalePersistsInsteadOfUsingDatabaseDefault()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var point = new DataPoint {
            Device = new Device { Code = "zero", Name = "Zero" },
            Tag = "zero.value", Name = "Value", Scale = 0, Offset = 12
        };
        context.Db.DataPoints.Add(point);
        await context.Db.SaveChangesAsync();
        context.Db.ChangeTracker.Clear();
        var saved = await context.Db.DataPoints.SingleAsync();
        Assert.Equal(0, saved.Scale);
        Assert.Equal(12, saved.Offset);
    }

    [Fact]
    public void AddressSuffixAndTypeDetermineBitAndWidth()
    {
        var point = new DataPoint { Address = "40001.4", DataType = DataValueType.Int16 };
        Assert.Null(ModbusPointConfiguration.Normalize(point));
        Assert.Equal("40001.4", point.Address);
        Assert.Equal((byte)4, ModbusAddress.Parse(point.Address).BitIndex);
        Assert.Equal(DataValueType.Bool, point.DataType);
        Assert.Equal((byte)1, point.RegisterLength);
        point.Address = "40005";
        point.DataType = DataValueType.Float64;
        Assert.Null(ModbusPointConfiguration.Normalize(point));
        Assert.Equal((byte)4, point.RegisterLength);
        point.Address = "40001.16";
        Assert.NotNull(ModbusPointConfiguration.Normalize(point));
    }

    [Fact]
    public void TransformPreservesIdentityAndBooleanAndRejectsOverflow()
    {
        var point = new DataPoint();
        Assert.IsType<short>(ModbusPointConfiguration.ApplyTransform(point, (short)200));
        point.Scale = 0.5;
        point.Offset = 10;
        Assert.Equal(110d, ModbusPointConfiguration.ApplyTransform(point, (short)200));
        Assert.Equal(true, ModbusPointConfiguration.ApplyTransform(point, true));
        Assert.Null(ModbusPointConfiguration.ApplyTransform(point, null));
        point.Scale = double.MaxValue;
        Assert.Null(ModbusPointConfiguration.ApplyTransform(point, 200));
    }

    [Fact]
    public async Task OldSchemaGetsDefaultsAndManagedRuleMigratesExactlyOnce()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var point = await context.AddPointAsync();
        context.Db.DataPointRules.Add(new DataPointRule {
            Name = "点位解析：倍率与偏移", RuleType = RuleType.Transform,
            DataPointIds = [point.Id], RuleConfig = "{\"TransformType\":1,\"Scale\":0.5,\"Offset\":10}"
        });
        await context.Db.SaveChangesAsync();
        context.Db.ChangeTracker.Clear();
        await context.Db.Database.ExecuteSqlRawAsync("ALTER TABLE DataPoints DROP COLUMN Scale");
        await context.Db.Database.ExecuteSqlRawAsync("ALTER TABLE DataPoints DROP COLUMN Offset");
        async Task Run(string method) => await (Task)typeof(DatabaseInitializationExtensions)
            .GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [context.Db])!;
        await Run("SyncEntityColumnsAsync");
        var restored = await context.Db.DataPoints.SingleAsync();
        Assert.Equal(1, restored.Scale);
        Assert.Equal(0, restored.Offset);
        await Run("MigratePointTransformsAsync");
        await Run("MigratePointTransformsAsync");
        context.Db.ChangeTracker.Clear();
        restored = await context.Db.DataPoints.SingleAsync();
        Assert.Equal(0.5, restored.Scale);
        Assert.Equal(10, restored.Offset);
        Assert.False((await context.Db.DataPointRules.SingleAsync()).IsEnabled);
    }
}
