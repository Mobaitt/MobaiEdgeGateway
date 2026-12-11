// 业务说明：本测试模块围绕网关业务规则、异常处理与运行生命周期验证正常流程、异常处理和生命周期边界，确保问题能以自动化场景稳定复现。
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Infrastructure.Communication;
using EdgeGateway.Infrastructure.Communication.Modbus;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using NModbus;
using NModbus.Data;
using Xunit;

namespace EdgeGateway.Tests;
/// <summary>
/// 验证网关业务规则、异常处理与运行生命周期的关键业务行为，重点覆盖输入边界、失败恢复和并发时的结果一致性。
/// </summary>

public class PointDiagnosticTests
{
    [Fact]
    public async Task DisconnectedReadIsCommunicationFailure()
    {
        var strategy = new EdgeGateway.Infrastructure.Communication.Modbus.ModbusCollectionStrategy(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<EdgeGateway.Infrastructure.Communication.Modbus.ModbusCollectionStrategy>.Instance);
        await Assert.ThrowsAsync<IOException>(() => strategy.ReadAsync([], _ => Task.CompletedTask));
    }

    [Fact]
    public async Task ManualReadIncludesRegistersAndEngineeringValueWithoutPublishingToCollection()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var factory = new ModbusFactory();
        ISlaveDataStore dataStore = new SlaveDataStore();
        dataStore.HoldingRegisters.WritePoints(0, [200]);
        var slaveNetwork = factory.CreateSlaveNetwork(listener);
        slaveNetwork.AddSlave(factory.CreateSlave(1, dataStore));
        var listening = Task.Run(() => slaveNetwork.ListenAsync());
        await using var context = await GatewayTestContext.CreateAsync();
        var point = await context.AddPointAsync();
        point.Device!.Protocol = CollectionProtocol.Modbus;
        point.Device.Address = "127.0.0.1";
        point.Device.Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        point.Device.IsEnabled = false; // 停止采集的设备仍可执行显式只读诊断。
        point.Address = "40001";
        point.Scale = 0.5;
        point.Offset = 10;
        await context.Db.SaveChangesAsync();
        try
        {
            var service = context.Scope.ServiceProvider.GetRequiredService<DataPointDiagnosticService>();
            var registry = context.Services.GetRequiredService<CollectionStrategyRegistry>();
            var retainedStrategy = registry.Resolve(CollectionProtocol.Modbus, point.DeviceId);
            var result = await service.ReadAsync(point.DeviceId, point.Id);
            Assert.Equal(new ushort[] { 200 }, result.Sample.RawRegisters);
            Assert.Equal((short)200, result.Sample.RawValue);
            Assert.Equal(110d, result.Sample.Value);
            Assert.Equal(DataQuality.Good, result.Sample.Quality);
            Assert.Null(result.Sample.ErrorMessage);
            Assert.Empty(context.Collection.GetDeviceRealtimeData(point.DeviceId));
            Assert.False(retainedStrategy.IsConnected);
            await registry.ReleaseAsync(CollectionProtocol.Modbus, point.DeviceId, retainedStrategy);
        }
        finally
        {
            slaveNetwork.Dispose();
            listener.Stop();
            await Task.WhenAny(listening, Task.Delay(2000));
        }
    }
}
