// 业务说明：验证点位快照严格按设备会话、点位配置与采样顺序提交，避免旧通信结果覆盖新质量状态。
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Runtime.Collection;
using Xunit;

namespace EdgeGateway.Tests.Unit;

public sealed class SnapshotVersionOrderingTests
{
    [Fact]
    public void LateGoodSampleCannotReplaceNewerBadAndFollowingGoodCanRecover()
    {
        var store = new SnapshotStore();
        var lateRuleSideEffectCommitted = false;
        var good = CreateSample(DataQuality.Good, 12);
        var bad = CreateSample(DataQuality.Bad, null);

        Assert.True(store.TryPublish(good, DateTime.UtcNow, new SampleVersion(4, 7, 100)));
        Assert.True(store.TryPublish(bad, DateTime.MinValue, new SampleVersion(4, 7, 101)));

        Assert.False(store.TryApplyForNewerVersion(
            good.DataPointId,
            new SampleVersion(4, 7, 100),
            () => true,
            () => lateRuleSideEffectCommitted = true));
        Assert.False(store.TryPublish(good, DateTime.UtcNow, new SampleVersion(4, 7, 100)));

        var current = Assert.Single(store.GetDeviceSnapshots(good.DeviceId));
        Assert.Equal(DataQuality.Bad, current.Data.Quality);
        Assert.Null(current.Data.Value);
        Assert.False(lateRuleSideEffectCommitted);

        var recovered = CreateSample(DataQuality.Good, 13);
        Assert.True(store.TryPublish(recovered, DateTime.UtcNow, new SampleVersion(4, 7, 102)));
        Assert.Equal(13, Assert.Single(store.GetDeviceSnapshots(good.DeviceId)).Data.Value);
    }

    [Fact]
    public void SessionAndConfigurationVersionsTakePrecedenceOverSequenceAndEqualVersionIsIdempotent()
    {
        var store = new SnapshotStore();
        var sample = CreateSample(DataQuality.Good, 1);

        Assert.True(store.TryPublish(sample, DateTime.UtcNow, new SampleVersion(1, 9, 1000)));
        Assert.False(store.TryPublish(sample, DateTime.UtcNow, new SampleVersion(1, 9, 1000)));
        Assert.False(store.TryPublish(sample, DateTime.UtcNow, new SampleVersion(1, 8, 2000)));
        Assert.True(store.TryPublish(sample, DateTime.UtcNow, new SampleVersion(2, 1, 1)));
    }

    [Fact]
    public void SamplesForDifferentPointsKeepIndependentOrderingWatermarks()
    {
        var store = new SnapshotStore();
        var first = CreateSample(DataQuality.Good, 10, pointId: 31);
        var second = CreateSample(DataQuality.Good, 20, pointId: 32);

        Assert.True(store.TryPublish(first, DateTime.UtcNow, new SampleVersion(1, 1, 10)));
        Assert.True(store.TryPublish(second, DateTime.UtcNow, new SampleVersion(1, 1, 5)));
        Assert.True(store.TryPublish(first, DateTime.UtcNow, new SampleVersion(1, 1, 11)));
        Assert.False(store.TryPublish(second, DateTime.UtcNow, new SampleVersion(1, 1, 4)));
    }

    private static CollectedData CreateSample(DataQuality quality, object? value, int pointId = 31) => new()
    {
        DataPointId = pointId,
        DeviceId = 6,
        Tag = $"device.{pointId}",
        DataPointName = $"点位 {pointId}",
        Value = value,
        Quality = quality,
        Timestamp = DateTime.UtcNow
    };
}
