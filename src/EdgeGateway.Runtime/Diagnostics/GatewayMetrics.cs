using System.Diagnostics;
using System.Diagnostics.Metrics;
using EdgeGateway.Application.Collection.Models;

namespace EdgeGateway.Runtime.Diagnostics;

/// <summary>Low-cardinality runtime metrics that can be consumed by dotnet-counters or an OpenTelemetry listener.</summary>
public static class GatewayMetrics
{
    public const string MeterName = "MobaiEdgeGateway.Runtime";
    public const string ActivitySourceName = "MobaiEdgeGateway.Runtime";
    private static readonly Meter Meter = new(MeterName, "1.0.0");
    public static ActivitySource ActivitySource { get; } = new(ActivitySourceName, "1.0.0");
    private static readonly UpDownCounter<long> ActiveDevices =
        Meter.CreateUpDownCounter<long>("edgegateway.devices.active", "{device}");
    private static readonly Counter<long> ReadBatches =
        Meter.CreateCounter<long>("edgegateway.collection.batches", "{batch}");
    private static readonly Counter<long> PointResults =
        Meter.CreateCounter<long>("edgegateway.collection.points", "{point}");
    private static readonly Histogram<double> ReadDuration =
        Meter.CreateHistogram<double>("edgegateway.collection.duration", "s");

    public static void DeviceStarted(string protocol)
    {
        var tags = new TagList { { "protocol", protocol } };
        ActiveDevices.Add(1, tags);
    }

    public static void DeviceStopped(string protocol)
    {
        var tags = new TagList { { "protocol", protocol } };
        ActiveDevices.Add(-1, tags);
    }

    public static void RecordRead(string protocol, CollectionResult result, TimeSpan elapsed)
    {
        var outcome = !result.ConnectionHealthy
            ? "unhealthy"
            : result.FailureCount == 0
                ? "success"
                : result.SuccessCount > 0 ? "partial" : "failure";

        var batchTags = new TagList { { "protocol", protocol }, { "outcome", outcome } };
        ReadBatches.Add(1, batchTags);

        RecordPointResult(protocol, "success", result.SuccessCount);
        RecordPointResult(protocol, "failure", result.FailureCount);

        var duration = result.Duration > TimeSpan.Zero ? result.Duration : elapsed;
        ReadDuration.Record(Math.Max(0, duration.TotalSeconds), batchTags);
    }

    public static void RecordReadFailure(string protocol, int requestedPoints, TimeSpan elapsed, bool timedOut)
    {
        var outcome = timedOut ? "timeout" : "error";
        var batchTags = new TagList { { "protocol", protocol }, { "outcome", outcome } };
        ReadBatches.Add(1, batchTags);
        RecordPointResult(protocol, "failure", requestedPoints);
        ReadDuration.Record(Math.Max(0, elapsed.TotalSeconds), batchTags);
    }

    private static void RecordPointResult(string protocol, string outcome, int count)
    {
        if (count <= 0)
            return;

        var tags = new TagList { { "protocol", protocol }, { "outcome", outcome } };
        PointResults.Add(count, tags);
    }
}
