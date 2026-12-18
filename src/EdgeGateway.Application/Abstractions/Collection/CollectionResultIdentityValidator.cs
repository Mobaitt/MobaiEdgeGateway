// 业务说明：按照本轮请求的点位身份校验驱动回包，避免错位或重复样本进入实时数据链路。
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Domain.DataPoints;

namespace EdgeGateway.Application.Abstractions.Collection;

/// <summary>校验设备驱动返回的采样身份，不按数组顺序把结果重新绑定到点位。</summary>
public static class CollectionResultIdentityValidator
{
    /// <summary>过滤未知或错误身份，重复与缺失的轮询结果转为明确的 Bad 状态。</summary>
    public static CollectionResult Validate(
        CollectionResult result,
        IReadOnlyList<DataPoint> requestedPoints,
        string deviceName,
        bool requireCompleteBatch,
        out int rejectedSampleCount)
    {
        var requestedById = requestedPoints.ToDictionary(point => point.Id);
        var receivedById = new Dictionary<int, List<CollectedData>>();
        var invalidIds = new HashSet<int>();
        rejectedSampleCount = 0;
        var requestCountMismatch = requireCompleteBatch && result.RequestedCount != requestedPoints.Count;
        if (requestCountMismatch)
        {
            rejectedSampleCount = result.Values.Count;
            var invalidBatch = requestedPoints
                .Select(point => CreateBadStatus(point, deviceName, "驱动报告的请求数量与本轮点位数量不一致。"))
                .ToArray();
            return CollectionResult.Create(invalidBatch, requestedPoints.Count, result.ConnectionHealthy, result.Duration);
        }

        foreach (var sample in result.Values)
        {
            if (!requestedById.TryGetValue(sample.DataPointId, out var requested))
            {
                rejectedSampleCount++;
                continue;
            }

            if (sample.DeviceId != requested.DeviceId ||
                !string.Equals(sample.Tag, requested.Tag, StringComparison.Ordinal))
            {
                invalidIds.Add(requested.Id);
                rejectedSampleCount++;
                continue;
            }

            if (!receivedById.TryGetValue(requested.Id, out var matches))
            {
                matches = [];
                receivedById.Add(requested.Id, matches);
            }
            matches.Add(sample);
        }

        var validated = new List<CollectedData>(requestedPoints.Count);
        foreach (var point in requestedPoints)
        {
            receivedById.TryGetValue(point.Id, out var matches);
            if (invalidIds.Contains(point.Id) || matches is { Count: > 1 })
            {
                if (matches is { Count: > 1 })
                    rejectedSampleCount += matches.Count;
                validated.Add(CreateBadStatus(point, deviceName, "驱动返回了重复或不一致的点位身份。"));
                continue;
            }

            if (matches is { Count: 1 })
            {
                var sample = matches[0];
                validated.Add(new CollectedData
                {
                    Tag = point.Tag,
                    DataPointName = point.Name,
                    DataPointId = point.Id,
                    DeviceId = point.DeviceId,
                    DeviceName = deviceName,
                    Value = sample.Value,
                    RawValue = sample.RawValue,
                    RawRegisters = sample.RawRegisters,
                    ErrorMessage = sample.ErrorMessage,
                    Unit = point.Unit,
                    Quality = sample.Quality,
                    Timestamp = sample.Timestamp,
                    ReadBatchSize = result.RequestedCount
                });
                continue;
            }

            if (requireCompleteBatch)
                validated.Add(CreateBadStatus(point, deviceName, "驱动没有返回本轮请求的点位。"));
        }

        var requestedCount = requireCompleteBatch ? requestedPoints.Count : Math.Max(0, result.RequestedCount);
        return CollectionResult.Create(validated, requestedCount, result.ConnectionHealthy, result.Duration);
    }

    private static CollectedData CreateBadStatus(DataPoint point, string deviceName, string error) => new()
    {
        Tag = point.Tag,
        DataPointName = point.Name,
        DataPointId = point.Id,
        DeviceId = point.DeviceId,
        DeviceName = deviceName,
        Unit = point.Unit,
        Quality = DataQuality.Bad,
        Timestamp = DateTime.UtcNow,
        ErrorMessage = error
    };
}
