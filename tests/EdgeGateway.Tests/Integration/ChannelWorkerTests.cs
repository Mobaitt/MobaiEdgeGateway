using EdgeGateway.Application.Abstractions.Sending;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Sending.Models;
using EdgeGateway.Domain.Channels;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Infrastructure.Communication;
using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EdgeGateway.Tests;

public sealed class ChannelWorkerTests
{
    [Fact]
    public async Task SlowChannelDoesNotBlockOtherChannelsAndQueueKeepsLatestSnapshot()
    {
        var recorder = new QueueSendRecorder();
        await using var context = await GatewayTestContext.CreateAsync(services =>
        {
            services.AddSingleton(recorder);
            services.AddTransient<IndependentWorkerStrategy>();
        });

        context.Services.GetRequiredService<SendStrategyRegistry>()
            .Register<IndependentWorkerStrategy>(SendProtocol.Mqtt)
            .Register<IndependentWorkerStrategy>(SendProtocol.LocalFile);

        var device = new Device
        {
            Code = "worker-test-device",
            Name = "Worker test",
            Protocol = CollectionProtocol.Simulator,
            IsEnabled = true
        };
        var slowPoint = new DataPoint { Device = device, Name = "Slow value", Tag = "worker.slow", IsEnabled = true };
        var fastPoint = new DataPoint { Device = device, Name = "Fast value", Tag = "worker.fast", IsEnabled = true };
        context.Db.Devices.Add(device);
        context.Db.DataPoints.AddRange(slowPoint, fastPoint);

        var slowChannel = new Channel { Code = "slow", Name = "Slow", Protocol = SendProtocol.Mqtt, Endpoint = "unused", IsEnabled = true };
        var fastChannel = new Channel { Code = "fast", Name = "Fast", Protocol = SendProtocol.LocalFile, Endpoint = "unused", IsEnabled = true };
        context.Db.Channels.AddRange(slowChannel, fastChannel);
        await context.Db.SaveChangesAsync();
        context.Db.ChannelDataPointMappings.AddRange(
            new ChannelDataPointMapping { ChannelId = slowChannel.Id, DataPointId = slowPoint.Id, IsEnabled = true },
            new ChannelDataPointMapping { ChannelId = fastChannel.Id, DataPointId = fastPoint.Id, IsEnabled = true });
        await context.Db.SaveChangesAsync();

        await context.Sender.InitializeChannelsAsync();
        try
        {
            await context.Sender.DispatchAsync(CreateSnapshot(slowPoint, fastPoint, 1));
            await recorder.SlowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => recorder.Count("Fast") == 1);

            // These dispatches occur while the slow channel's first send is still blocked.
            await context.Sender.DispatchAsync(CreateSnapshot(slowPoint, fastPoint, 2));
            await context.Sender.DispatchAsync(CreateSnapshot(slowPoint, fastPoint, 3));
            await WaitUntilAsync(() => recorder.Count("Fast") == 3);
            Assert.False(recorder.SlowRelease.Task.IsCompleted);

            recorder.SlowRelease.TrySetResult();
            await WaitUntilAsync(() => recorder.Count("Slow") == 2);

            Assert.Equal(new[] { 1, 3 }, recorder.ValuesFor("Slow"));
            Assert.Equal(new[] { 1, 2, 3 }, recorder.ValuesFor("Fast"));
        }
        finally
        {
            recorder.SlowRelease.TrySetResult();
        }
    }

    private static List<CollectedData> CreateSnapshot(DataPoint slowPoint, DataPoint fastPoint, int value) =>
    [
        new CollectedData { DataPointId = slowPoint.Id, DeviceId = slowPoint.DeviceId, Tag = slowPoint.Tag, Value = value },
        new CollectedData { DataPointId = fastPoint.Id, DeviceId = fastPoint.DeviceId, Tag = fastPoint.Tag, Value = value }
    ];

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        for (var attempt = 0; attempt < 500; attempt++)
        {
            if (predicate())
                return;
            await Task.Delay(10);
        }
        Assert.True(predicate(), "Timed out waiting for channel worker sends.");
    }

    public sealed class QueueSendRecorder
    {
        private readonly ConcurrentQueue<(string Channel, int Value)> _values = new();
        public TaskCompletionSource SlowStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SlowRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Count(string channelName) => _values.Count(value => value.Channel == channelName);
        public int[] ValuesFor(string channelName) => _values.Where(value => value.Channel == channelName).Select(value => value.Value).ToArray();

        public async Task SendAsync(SendPackage package, CancellationToken cancellationToken)
        {
            if (package.Channel.Name == "Slow")
            {
                SlowStarted.TrySetResult();
                await SlowRelease.Task.WaitAsync(cancellationToken);
            }

            var value = Convert.ToInt32(package.DataList.Single().Value);
            _values.Enqueue((package.Channel.Name, value));
        }
    }

    public sealed class IndependentWorkerStrategy(QueueSendRecorder recorder) : ISendStrategy
    {
        public string ProtocolName => "WorkerTest";
        public Task InitializeAsync(Channel channel, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public async Task<SendResult> SendAsync(SendPackage package, CancellationToken cancellationToken = default)
        {
            await recorder.SendAsync(package, cancellationToken);
            return SendResult.Success(package.DataList.Count());
        }
        public Task DisposeAsync() => Task.CompletedTask;
    }
}
