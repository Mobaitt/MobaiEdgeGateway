// 业务说明：验证慢规则处理占满设备原始样本队列时，采集入口按有界等待背压并明确报告未接收数量。
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Runtime.Collection.Processing;
using Xunit;

namespace EdgeGateway.Tests.Integration;

/// <summary>覆盖设备采样队列满载时的有界接收和停机排空语义。</summary>
public sealed class RawDataQueueTests
{
    [Fact]
    public async Task NormalCompletionDrainsEveryAcceptedSampleWithoutCancellingProcessingToken()
    {
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConsumer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var processed = 0;
        var channel = new RawDataBus().CreateDeviceChannel(32, async envelope =>
        {
            if (Interlocked.Increment(ref processed) == 1)
            {
                firstStarted.TrySetResult();
                await releaseConsumer.Task.WaitAsync(envelope.CancellationToken);
            }
        });

        await channel.EnqueueBatchAsync(
            Enumerable.Range(0, 3).Select(CreateSample).ToArray(),
            3,
            5,
            CancellationToken.None,
            TimeSpan.FromSeconds(1));
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var draining = channel.CompleteAsync(cancelPendingProcessing: false);
        Assert.False(draining.IsCompleted);
        releaseConsumer.TrySetResult();
        await draining.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(3, channel.AcceptedCount);
        Assert.Equal(3, channel.ProcessedCount);
    }

    [Fact]
    public async Task FullRawQueue_UsesBoundedBackpressureAndReportsRejectedSamples()
    {
        var consumerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConsumer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var consumed = 0;
        var bus = new RawDataBus();
        var channel = bus.CreateDeviceChannel(31, async envelope =>
        {
            if (Interlocked.Increment(ref consumed) == 1)
            {
                consumerStarted.TrySetResult();
                await releaseConsumer.Task.WaitAsync(envelope.CancellationToken);
            }
        });

        try
        {
            await channel.EnqueueBatchAsync(
                [CreateSample(0)], 1, 1, CancellationToken.None, TimeSpan.FromSeconds(1));
            await consumerStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            var fullBatch = Enumerable.Range(1, RawDataBus.DefaultCapacity + 1).Select(CreateSample).ToArray();
            var timeout = await Assert.ThrowsAsync<RawDataAdmissionTimeoutException>(() => channel.EnqueueBatchAsync(
                fullBatch, 1, 1, CancellationToken.None, TimeSpan.FromMilliseconds(100)));

            Assert.Equal(RawDataBus.DefaultCapacity, timeout.AcceptedCount);
            Assert.Equal(fullBatch.Length, timeout.RequestedCount);
        }
        finally
        {
            releaseConsumer.TrySetResult();
            await channel.CompleteAsync();
        }
    }

    private static CollectedData CreateSample(int value) => new()
    {
        DeviceId = 31,
        DataPointId = value + 1,
        Tag = $"raw.{value}",
        Value = value,
        Quality = DataQuality.Good,
        Timestamp = DateTime.UtcNow
    };
}
