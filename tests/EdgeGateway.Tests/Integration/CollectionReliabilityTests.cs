using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Abstractions.Sending;
using EdgeGateway.Application.Collection;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Configuration;
using EdgeGateway.Application.Sending.Models;
using EdgeGateway.Runtime.Collection;
using EdgeGateway.Domain.Channels;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Infrastructure.Communication;
using EdgeGateway.Infrastructure.Communication.Modbus;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace EdgeGateway.Tests;

public class CollectionReliabilityTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SilentPeerIsInterruptedByDeadlineOrCallerCancellation(bool write, bool callerCancellation)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var options = Options.Create(new GatewayOptions { Collection = new CollectionOptions { CommunicationTimeoutMs = callerCancellation ? 5000 : 150 } });
        var strategy = new ModbusCollectionStrategy(NullLogger<ModbusCollectionStrategy>.Instance, options);
        var accepting = listener.AcceptTcpClientAsync();
        await strategy.ConnectAsync(new Device { Name = "Silent", Address = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port });
        using var peer = await accepting; // 接收 TCP 连接，但故意不返回 Modbus 响应。
        using var cancellation = new CancellationTokenSource();
        if (callerCancellation) cancellation.CancelAfter(50);
        var point = new DataPoint { Address = "40001", DataType = DataValueType.Int16 };
        var operation = write ? strategy.WriteAsync(point, (short)42, cancellation.Token)
            : strategy.ReadAsync([point], _ => Task.CompletedTask, cancellation.Token);
        if (callerCancellation)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(TimeSpan.FromSeconds(2)));
        else
            await Assert.ThrowsAsync<TimeoutException>(() => operation.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(strategy.IsConnected);
        await strategy.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task ExpiredSampleIsBadInPageAndActualSendPackage()
    {
        var clock = new ManualTimeProvider();
        var recorder = new RecordingSend();
        await using var context = await GatewayTestContext.CreateAsync(services => {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton(recorder);
        });
        var point = await context.AddPointAsync();
        context.Services.GetRequiredService<SendStrategyRegistry>().Register<RecordingSend>(SendProtocol.LocalFile);
        var channel = new Channel { Code = "freshness", Name = "Freshness", Protocol = SendProtocol.LocalFile, Endpoint = "unused", IsEnabled = true };
        context.Db.Channels.Add(channel);
        await context.Db.SaveChangesAsync();
        context.Db.ChannelDataPointMappings.Add(new ChannelDataPointMapping { ChannelId = channel.Id, DataPointId = point.Id, IsEnabled = true });
        await context.Db.SaveChangesAsync();
        await context.Sender.InitializeChannelsAsync();
        await context.Collection.OverrideDataPointValueAsync(point, (short)42, "test");
        var timestamp = Assert.Single(context.Collection.GetDeviceRealtimeData(point.DeviceId)).Timestamp;
        clock.Advance(TimeSpan.FromSeconds(31));
        var stale = Assert.Single(context.Collection.GetDeviceRealtimeData(point.DeviceId));
        Assert.Null(stale.Value);
        Assert.Equal(DataQuality.Bad, stale.Quality);
        Assert.Equal(timestamp, stale.Timestamp);
        Assert.Contains("过期", stale.ErrorMessage);
        await (Task)typeof(DataCollectionService).GetMethod("FlushSnapshotAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(context.Collection, [CancellationToken.None])!;
        await recorder.Sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var sent = Assert.Single(recorder.Values);
        Assert.Null(sent.Value);
        Assert.Equal(DataQuality.Bad, sent.Quality);
    }

    [Fact]
    public async Task TransportFailureInvalidatesLastGoodSampleImmediately()
    {
        var strategy = new FailingAfterFirstRead();
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton(strategy));
        var point = await context.AddPointAsync();
        point.Device!.PollingIntervalMs = 10;
        await context.Db.SaveChangesAsync();
        context.Services.GetRequiredService<CollectionStrategyRegistry>().Register<FailingAfterFirstRead>(CollectionProtocol.Simulator);
        await context.Collection.StartDeviceTaskByIdAsync(point.DeviceId);
        try
        {
            await strategy.Failed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            CollectedData? observed = null;
            for (var attempt = 0; attempt < 100; attempt++)
            {
                observed = context.Collection.GetDeviceRealtimeData(point.DeviceId).SingleOrDefault();
                if (observed?.Quality == DataQuality.Bad) break;
                await Task.Delay(10);
            }
            Assert.NotNull(observed);
            Assert.Null(observed.Value);
            Assert.Equal(DataQuality.Bad, observed.Quality);
            Assert.Contains("Disconnected", observed.ErrorMessage);
            Assert.Null(Assert.Single(context.Collection.GetDeviceSnapshotData(point.DeviceId)).Value);
        }
        finally { await context.Collection.StopDeviceAsync(point.DeviceId); }
    }

    [Fact]
    public void RuntimeHasNoPersistenceOrProtocolImplementationDependency()
    {
        var dependencies = typeof(DataCollectionService).Assembly.GetReferencedAssemblies().Select(assembly => assembly.Name!).ToArray();
        Assert.DoesNotContain(dependencies, name => name.Contains("Infrastructure") || name.Contains("EntityFrameworkCore") || name.Contains("Sqlite") || name.Contains("NModbus") || name.Contains("Newtonsoft"));
    }

    public sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }

    public sealed class RecordingSend : ISendStrategy
    {
        public List<CollectedData> Values { get; } = [];
        public TaskCompletionSource<CollectedData> Sent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ProtocolName => "LocalFile";
        public Task InitializeAsync(Channel channel, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<SendResult> SendAsync(SendPackage package, CancellationToken cancellationToken = default)
        {
            var values = package.DataList.ToList();
            Values.AddRange(values);
            if (values.Count > 0) Sent.TrySetResult(values[0]);
            return Task.FromResult(SendResult.Success(values.Count));
        }
        public Task DisposeAsync() => Task.CompletedTask;
    }

    public sealed class FailingAfterFirstRead : ICollectionStrategy
    {
        private int _reads;
        public TaskCompletionSource Failed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ProtocolName => "Simulator";
        public bool IsConnected => true;
        public Task ConnectAsync(Device device, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<object?> WriteAsync(DataPoint point, object? value, CancellationToken cancellationToken = default) => Task.FromResult(value);
        public async Task ReadAsync(IEnumerable<DataPoint> points, Func<CollectedData, Task> callback, CancellationToken cancellationToken = default)
        {
            if (++_reads > 1) { Failed.TrySetResult(); throw new IOException("Disconnected"); }
            foreach (var point in points) await callback(new CollectedData { DataPointId = point.Id, DeviceId = point.DeviceId, Tag = point.Tag, Value = (short)42 });
        }
    }
}
