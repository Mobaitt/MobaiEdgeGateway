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

    [Fact]
    public async Task LargeFailureBurstKeepsOnlyBoundedSanitizedSummariesAndAccurateCounters()
    {
        const int failureCount = 100000;
        var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempted = 0;
        var bus = new RawDataBus(recentFailureCapacity: 100, failureMessageLimit: 64);
        var channel = bus.CreateDeviceChannel(33, _ =>
        {
            if (Interlocked.Increment(ref attempted) == failureCount)
                processed.TrySetResult();
            throw new InvalidOperationException($"token=private-value {new string('x', 128)}");
        });

        await channel.EnqueueBatchAsync(
            Enumerable.Range(0, failureCount).Select(CreateSample).ToArray(),
            1,
            1,
            CancellationToken.None,
            TimeSpan.FromSeconds(10));
        var concurrentReaders = Enumerable.Range(0, 4).Select(readerIndex => Task.Run(() =>
        {
            for (var index = 0; index < 1000; index++)
                channel.GetRecentFailures();
        })).ToArray();

        await processed.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await Task.WhenAll(concurrentReaders).WaitAsync(TimeSpan.FromSeconds(5));
        await channel.CompleteAsync();

        Assert.Equal(failureCount, channel.TotalFailureCount);
        Assert.Equal(failureCount, channel.ConsecutiveFailureCount);
        Assert.Equal(100, channel.GetRecentFailures().Count);
        Assert.DoesNotContain("private-value", Assert.IsType<ProcessingFailureSummary>(channel.LastFailure).Message, StringComparison.Ordinal);
        Assert.True(channel.LastFailure!.Message.Length <= 64);
    }

    [Fact]
    public async Task SuccessfulProcessingResetsConsecutiveFailureCount()
    {
        var attempts = 0;
        var channel = new RawDataBus().CreateDeviceChannel(34, _ =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
                throw new InvalidOperationException("first sample failed");
            return Task.CompletedTask;
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => channel.PublishAsync(CreateSample(1), 1, 1, CancellationToken.None));
        Assert.Equal(1, channel.ConsecutiveFailureCount);
        await channel.PublishAsync(CreateSample(2), 1, 1, CancellationToken.None);
        await channel.CompleteAsync();

        Assert.Equal(1, channel.TotalFailureCount);
        Assert.Equal(0, channel.ConsecutiveFailureCount);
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
