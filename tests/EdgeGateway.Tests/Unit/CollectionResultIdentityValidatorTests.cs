// 业务说明：验证采集回包按设备、点位和 Tag 身份关联，禁止错误样本进入实时缓存。
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Domain.DataPoints;
using Xunit;

namespace EdgeGateway.Tests.Unit;

public sealed class CollectionResultIdentityValidatorTests
{
    [Fact]
    public void ExactIdentityIsAcceptedAndDisplayMetadataComesFromRequestedPoint()
    {
        var point = CreatePoint();
        var source = CreateSample(point);
        source.DataPointName = "驱动提交的错误名称";
        var result = CollectionResult.Create([source], 1, true, TimeSpan.FromMilliseconds(4));

        var validated = CollectionResultIdentityValidator.Validate(result, [point], "设备一", true, out var rejected);

        var sample = Assert.Single(validated.Values);
        Assert.Equal(0, rejected);
        Assert.Equal(point.Id, sample.DataPointId);
        Assert.Equal(point.Tag, sample.Tag);
        Assert.Equal(point.Name, sample.DataPointName);
        Assert.Equal("设备一", sample.DeviceName);
        Assert.Equal(DataQuality.Good, sample.Quality);
    }

    [Fact]
    public void DuplicateIdentityIsRejectedInsteadOfChoosingFirstValue()
    {
        var point = CreatePoint();
        var result = CollectionResult.Create([CreateSample(point), CreateSample(point, 22)], 1, true, TimeSpan.Zero);

        var validated = CollectionResultIdentityValidator.Validate(result, [point], "设备一", true, out var rejected);

        var sample = Assert.Single(validated.Values);
        Assert.Equal(2, rejected);
        Assert.Equal(DataQuality.Bad, sample.Quality);
        Assert.Null(sample.Value);
        Assert.Contains("重复", sample.ErrorMessage);
    }

    [Fact]
    public void UnknownAndMismatchedIdentityCannotBeMappedByPosition()
    {
        var requested = CreatePoint();
        var wrong = new DataPoint
        {
            Id = requested.Id + 10,
            DeviceId = requested.DeviceId,
            Tag = requested.Tag,
            Name = requested.Name,
            DataType = requested.DataType,
            RegisterLength = requested.RegisterLength
        };
        var wrongDevice = CreateSample(requested);
        wrongDevice.DeviceId++;
        var result = CollectionResult.Create([CreateSample(wrong), wrongDevice], 1, true, TimeSpan.Zero);

        var validated = CollectionResultIdentityValidator.Validate(result, [requested], "设备一", true, out var rejected);

        var sample = Assert.Single(validated.Values);
        Assert.Equal(2, rejected);
        Assert.Equal(requested.Id, sample.DataPointId);
        Assert.Equal(DataQuality.Bad, sample.Quality);
        Assert.Null(sample.Value);
    }

    [Fact]
    public void SubscriptionUpdatesDoNotMarkUnchangedPointsAsMissing()
    {
        var requested = new[]
        {
            CreatePoint(),
            new DataPoint
            {
                Id = 8,
                DeviceId = 3,
                Name = "第二点位",
                Tag = "device.second",
                DataType = DataValueType.Int16,
                RegisterLength = 1
            }
        };
        var result = CollectionResult.Create([CreateSample(requested[0])], 1, true, TimeSpan.Zero);

        var validated = CollectionResultIdentityValidator.Validate(result, requested, "设备一", false, out var rejected);

        Assert.Equal(0, rejected);
        Assert.Single(validated.Values);
        Assert.Equal(requested[0].Id, validated.Values[0].DataPointId);
    }

    private static DataPoint CreatePoint() => new()
    {
        Id = 7,
        DeviceId = 3,
        Name = "目标点位",
        Tag = "device.point",
        Unit = "℃",
        DataType = DataValueType.Int16,
        RegisterLength = 1
    };

    private static CollectedData CreateSample(DataPoint point, short value = 12) => new()
    {
        DeviceId = point.DeviceId,
        DataPointId = point.Id,
        Tag = point.Tag,
        DataPointName = point.Name,
        Value = value,
        RawValue = value,
        Unit = point.Unit,
        Quality = DataQuality.Good,
        Timestamp = DateTime.UtcNow
    };
}
