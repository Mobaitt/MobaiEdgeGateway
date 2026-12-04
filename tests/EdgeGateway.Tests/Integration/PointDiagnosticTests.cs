using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Infrastructure.Communication;
using EdgeGateway.Infrastructure.Communication.Modbus;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Modbus.Data;
using Modbus.Device;
using Xunit;

namespace EdgeGateway.Tests;

public class PointDiagnosticTests
{
    [Fact]
    public async Task DisconnectedReadIsCommunicationFailure()
    {
        var strategy = new EdgeGateway.Infrastructure.Communication.Modbus.ModbusCollectionStrategy(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<EdgeGateway.Infrastructure.Communication.Modbus.ModbusCollectionStrategy>.Instance);
        await Assert.ThrowsAsync<IOException>(() => strategy.ReadAsync([], _ => { }));
    }

    [Fact]
    public async Task ManualReadIncludesRegistersAndEngineeringValueWithoutPublishingToCollection()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var slave = ModbusTcpSlave.CreateTcp(1, listener);
        slave.DataStore = DataStoreFactory.CreateDefaultDataStore();
        slave.DataStore.HoldingRegisters[1] = 200;
        var listening = Task.Run(slave.Listen);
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
            var result = await service.ReadAsync(point.DeviceId, point.Id);
            Assert.Equal(new ushort[] { 200 }, result.Sample.RawRegisters);
            Assert.Equal((short)200, result.Sample.RawValue);
            Assert.Equal(110d, result.Sample.Value);
            Assert.Equal(DataQuality.Good, result.Sample.Quality);
            Assert.Null(result.Sample.ErrorMessage);
            Assert.Empty(context.Collection.GetDeviceRealtimeData(point.DeviceId));
            Assert.False(context.Services.GetRequiredService<CollectionStrategyRegistry>().Resolve(CollectionProtocol.Modbus, point.DeviceId).IsConnected);
        }
        finally
        {
            slave.Dispose();
            listener.Stop();
            await Task.WhenAny(listening, Task.Delay(2000));
        }
    }
}
