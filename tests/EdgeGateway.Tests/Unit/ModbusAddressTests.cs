// 业务说明：本测试模块围绕Modbus 点位地址、寄存器读写与设备连接验证正常流程、异常处理和生命周期边界，确保问题能以自动化场景稳定复现。
using EdgeGateway.Domain.Channels;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Modbus;
using EdgeGateway.Infrastructure.Communication.Modbus;
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using System.Net;
using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NModbus;
using NModbus.Data;
using Xunit;

namespace EdgeGateway.Tests;
/// <summary>
/// 验证Modbus 点位地址、寄存器读写与设备连接的关键业务行为，重点覆盖输入边界、失败恢复和并发时的结果一致性。
/// </summary>

public class ModbusAddressTests
{
    [Theory]
    [InlineData("00001", 1, 0)]
    [InlineData("10001", 2, 0)]
    [InlineData("30001", 4, 0)]
    [InlineData("40001", 3, 0)]
    [InlineData("40005", 3, 4)]
    [InlineData("410000", 3, 9999)]
    [InlineData("465536", 3, 65535)]
    public void ReferenceAddressDeterminesAreaAndZeroBasedOffset(string text, int function, int offset)
    {
        var address = ModbusAddress.Parse(text);
        Assert.Equal(function, address.FunctionCode);
        Assert.Equal(offset, address.Offset);
        Assert.Equal(text, address.ToString());
    }

    [Theory]
    [InlineData("40001.0", 0)]
    [InlineData("40001.15", 15)]
    [InlineData("30001.4", 4)]
    public void RegisterBitIsPartOfCanonicalAddress(string text, int bit)
    {
        var address = ModbusAddress.Parse(text);
        Assert.Equal((byte?)bit, address.BitIndex);
        Assert.Equal(text, address.ToString());
        var point = new DataPoint { Address = text, DataType = DataValueType.Int32 };
        Assert.Null(ModbusPointConfiguration.Normalize(point));
        Assert.Equal(DataValueType.Bool, point.DataType);
        Assert.Equal((byte)1, point.RegisterLength);
        Assert.Equal(text, point.Address);
    }

    [Theory]
    [InlineData("4")]
    [InlineData("40000")]
    [InlineData("20001")]
    [InlineData("465537")]
    [InlineData("40001.16")]
    [InlineData("40001.-1")]
    [InlineData("40001.")]
    [InlineData("40001.1.2")]
    [InlineData("00001.1")]
    public void InvalidOrAmbiguousAddressesAreRejected(string text) =>
        Assert.Throws<FormatException>(() => ModbusAddress.Parse(text));

    [Fact]
    public void InputAreaCannotBeControllable()
    {
        Assert.NotNull(ModbusPointConfiguration.Normalize(new DataPoint { Address = "30001", IsControllable = true }));
        Assert.NotNull(ModbusPointConfiguration.Normalize(new DataPoint { Address = "00001", DataType = DataValueType.Int16 }));
    }

    [Fact]
    public async Task MigrationPreservesWireOffsetsTemplatesAndMappingIds()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var point = await context.AddPointAsync();
        point.Device!.Protocol = CollectionProtocol.Modbus;
        point.Address = "40001"; // 旧版实际读的是偏移 1，新版须保存为 40002。
        var coil = new DataPoint { DeviceId = point.DeviceId, Name = "Coil", Tag = "test.coil", Address = "4", DataType = DataValueType.Bool };
        context.Db.DataPoints.Add(coil);
        context.Db.DataPointTemplates.Add(new DataPointTemplate {
            Name = "Legacy", Protocol = CollectionProtocol.Modbus,
            PointsJson = "[{\"address\":\"4\",\"modbusFunctionCode\":1,\"tagSuffix\":\"coil\"}]"
        });
        var channel = new Channel { Code = "channel", Name = "Channel" };
        context.Db.Channels.Add(channel);
        await context.Db.SaveChangesAsync();
        context.Db.ChannelDataPointMappings.Add(new ChannelDataPointMapping { ChannelId = channel.Id, DataPointId = point.Id });
        await context.Db.SaveChangesAsync();
        await context.Db.Database.ExecuteSqlRawAsync("ALTER TABLE DataPoints ADD COLUMN ModbusFunctionCode INTEGER DEFAULT 3");
        await context.Db.Database.ExecuteSqlInterpolatedAsync($"UPDATE DataPoints SET ModbusFunctionCode = 1 WHERE Id = {coil.Id}");
        await ModbusAddressMigration.ApplyAsync(context.Db);
        await ModbusAddressMigration.ApplyAsync(context.Db);
        context.Db.ChangeTracker.Clear();
        Assert.Equal("40002", (await context.Db.DataPoints.FindAsync(point.Id))!.Address);
        Assert.Equal("00005", (await context.Db.DataPoints.FindAsync(coil.Id))!.Address);
        Assert.Equal(point.Id, (await context.Db.ChannelDataPointMappings.SingleAsync()).DataPointId);
        var json = (await context.Db.DataPointTemplates.SingleAsync()).PointsJson;
        Assert.Contains("00005", json);
        Assert.DoesNotContain("modbusFunctionCode", json);
        await context.Db.Database.OpenConnectionAsync();
        await using var command = context.Db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('DataPoints') WHERE name='ModbusFunctionCode'";
        Assert.Equal(0L, await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task InvalidLegacyAddressRollsBackEntireMigration()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var point = await context.AddPointAsync();
        point.Device!.Protocol = CollectionProtocol.Modbus;
        point.Address = "invalid";
        await context.Db.SaveChangesAsync();
        await context.Db.Database.ExecuteSqlRawAsync("ALTER TABLE DataPoints ADD COLUMN ModbusFunctionCode INTEGER DEFAULT 3");
        await Assert.ThrowsAsync<FormatException>(() => ModbusAddressMigration.ApplyAsync(context.Db));
        await context.Db.Database.ExecuteSqlRawAsync("UPDATE DataPoints SET ModbusFunctionCode = 3");
        Assert.Equal("invalid", (await context.Db.DataPoints.AsNoTracking().SingleAsync()).Address);
    }

    [Fact]
    public async Task TcpReadAndWriteUseAddressAreaAndOffset()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var factory = new ModbusFactory();
        ISlaveDataStore dataStore = new SlaveDataStore();
        dataStore.CoilDiscretes.WritePoints(0, [true]);
        dataStore.CoilInputs.WritePoints(0, [true]);
        dataStore.InputRegisters.WritePoints(0, [5678]);
        dataStore.HoldingRegisters.WritePoints(0, [1234]);
        dataStore.HoldingRegisters.WritePoints(3, [0x8000]);
        var slaveNetwork = factory.CreateSlaveNetwork(listener);
        slaveNetwork.AddSlave(factory.CreateSlave(1, dataStore));
        var listening = Task.Run(() => slaveNetwork.ListenAsync());
        var strategy = new ModbusCollectionStrategy(NullLogger<ModbusCollectionStrategy>.Instance);
        await strategy.ConnectAsync(new Device { Name = "Test", Address = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port });
        var points = new[] {
            new DataPoint { Id = 1, Address = "00001", DataType = DataValueType.Bool },
            new DataPoint { Id = 2, Address = "10001", DataType = DataValueType.Bool },
            new DataPoint { Id = 3, Address = "30001", DataType = DataValueType.Int16 },
            new DataPoint { Id = 4, Address = "40001", DataType = DataValueType.Int16 },
            new DataPoint { Id = 5, Address = "40001.4", DataType = DataValueType.Bool },
            new DataPoint { Id = 6, Address = "40001.10", DataType = DataValueType.Bool },
            new DataPoint { Id = 7, Address = "40001.15", DataType = DataValueType.Bool, ModbusByteOrder = ModbusByteOrder.BADC },
            new DataPoint { Id = 8, Address = "40004", DataType = DataValueType.Bool }
        };
        try
        {
            var values = new Dictionary<int, object?>();
            await strategy.ReadAsync(points, data =>
            {
                values[data.DataPointId] = data.Value;
                return Task.CompletedTask;
            });
            Assert.Equal(true, values[1]);
            Assert.Equal(true, values[2]);
            Assert.Equal((short)5678, values[3]);
            Assert.Equal((short)1234, values[4]);
            Assert.Equal(true, values[5]);
            Assert.Equal(true, values[6]);
            Assert.Equal(true, values[7]);
            Assert.Equal(true, values[8]);
            await strategy.WriteAsync(points[4], false);
            Assert.Equal((ushort)(1234 & ~(1 << 4)), dataStore.HoldingRegisters.ReadPoints(0, 1)[0]);
            await strategy.WriteAsync(points[6], false);
            Assert.Equal((ushort)(1234 & ~(1 << 4) & ~(1 << 7)), dataStore.HoldingRegisters.ReadPoints(0, 1)[0]);
            await strategy.WriteAsync(points[0], false);
            await strategy.WriteAsync(points[3], (short)2468);
            Assert.False(dataStore.CoilDiscretes.ReadPoints(0, 1)[0]);
            Assert.Equal((ushort)2468, dataStore.HoldingRegisters.ReadPoints(0, 1)[0]);
            await Assert.ThrowsAsync<InvalidOperationException>(() => strategy.WriteAsync(points[7], false));
            await Assert.ThrowsAsync<InvalidOperationException>(() => strategy.WriteAsync(points[7], true));
            Assert.Equal((ushort)0x8000, dataStore.HoldingRegisters.ReadPoints(3, 1)[0]);
            await Assert.ThrowsAsync<InvalidOperationException>(() => strategy.WriteAsync(points[2], (short)1));
        }
        finally
        {
            await strategy.DisconnectAsync();
            slaveNetwork.Dispose();
            listener.Stop();
            await Task.WhenAny(listening, Task.Delay(2000));
        }
    }
}
