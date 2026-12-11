// 业务说明：统一记录跨采集、排队、协议和关闭流程的低基数指标，避免运行状态分散后无法关联诊断。
using System.Diagnostics.Metrics;
using EdgeGateway.Application.Sending.Models;

namespace EdgeGateway.Application.Diagnostics;

/// <summary>为网关跨层业务流程提供低基数运行指标。</summary>
public static class GatewayInstrumentation
{
    public const string MeterName = "MobaiEdgeGateway.Runtime";

    private static readonly Meter Meter = new(MeterName, "1.0.0");
    private static readonly Counter<long> Ingress = Meter.CreateCounter<long>("gateway.ingress", "{message}");
    private static readonly Counter<long> Acknowledged = Meter.CreateCounter<long>("gateway.delivery.acknowledged", "{message}");
    private static readonly Counter<long> Retried = Meter.CreateCounter<long>("gateway.delivery.retry", "{message}");
    private static readonly Counter<long> Terminal = Meter.CreateCounter<long>("gateway.delivery.terminal", "{message}");
    private static readonly Counter<long> ProcessingFailures = Meter.CreateCounter<long>("gateway.processing.failures", "{sample}");
    private static readonly Counter<long> RawIngressRejected = Meter.CreateCounter<long>("gateway.raw_ingress.rejected", "{sample}");
    private static readonly Counter<long> ShutdownIncomplete = Meter.CreateCounter<long>("gateway.shutdown.incomplete", "{shutdown}");
    private static readonly Histogram<double> ProcessingDuration = Meter.CreateHistogram<double>("gateway.processing.duration", "s");
    private static readonly Histogram<double> ConnectionWaitDuration = Meter.CreateHistogram<double>("gateway.connection.wait.duration", "s");
    private static readonly Histogram<double> ShutdownDuration = Meter.CreateHistogram<double>("gateway.shutdown.duration", "s");
    private static long _queueDepth;
    private static long _storageBytes;
    private static long _storageQuotaBytes;
    private static double _oldestPendingAgeSeconds;

    private static readonly ObservableGauge<long> QueueDepth = Meter.CreateObservableGauge(
        "gateway.queue.depth", () => Volatile.Read(ref _queueDepth), "{message}");
    private static readonly ObservableGauge<double> OldestPendingAge = Meter.CreateObservableGauge(
        "gateway.queue.oldest_age", () => Volatile.Read(ref _oldestPendingAgeSeconds), "s");
    private static readonly ObservableGauge<long> StorageBytes = Meter.CreateObservableGauge(
        "gateway.storage.bytes", () => Volatile.Read(ref _storageBytes), "By");
    private static readonly ObservableGauge<long> StorageQuota = Meter.CreateObservableGauge(
        "gateway.storage.quota", () => Volatile.Read(ref _storageQuotaBytes), "By");

    /// <summary>按有限状态标签统计快照进入发送通道的结果。</summary>
    public static void RecordIngress(IngressStatus status)
    {
        var result = status switch
        {
            IngressStatus.Accepted => "accepted",
            IngressStatus.Coalesced => "coalesced",
            IngressStatus.Skipped => "skipped",
            _ => "rejected"
        };
        Ingress.Add(1, new KeyValuePair<string, object?>("result", result));
    }

    /// <summary>更新可靠队列深度、最老消息时长及数据库占用仪表值。</summary>
    public static void UpdateQueue(long depth, double oldestAgeSeconds, long storageBytes, long quotaBytes)
    {
        Volatile.Write(ref _queueDepth, Math.Max(0, depth));
        Volatile.Write(ref _oldestPendingAgeSeconds, Math.Max(0, oldestAgeSeconds));
        Volatile.Write(ref _storageBytes, Math.Max(0, storageBytes));
        Volatile.Write(ref _storageQuotaBytes, Math.Max(0, quotaBytes));
    }

    /// <summary>记录可靠消息持久化状态发生的确认、重试或终态转换。</summary>
    public static void RecordDeliveryAcknowledged() => Acknowledged.Add(1);
    public static void RecordDeliveryRetry() => Retried.Add(1);
    public static void RecordDeliveryTerminal(long count = 1)
    {
        if (count > 0)
            Terminal.Add(count);
    }

    /// <summary>记录规则处理耗时及明确失败的样本数。</summary>
    public static void RecordProcessing(TimeSpan elapsed, bool failed)
    {
        ProcessingDuration.Record(Math.Max(0, elapsed.TotalSeconds));
        if (failed)
            ProcessingFailures.Add(1);
    }

    /// <summary>记录原始采样队列因容量背压而拒绝接收的样本数。</summary>
    public static void RecordRawIngressRejected(long count)
    {
        if (count > 0)
            RawIngressRejected.Add(count);
    }

    /// <summary>记录共享物理连接等待时间。</summary>
    public static void RecordConnectionWait(TimeSpan elapsed) =>
        ConnectionWaitDuration.Record(Math.Max(0, elapsed.TotalSeconds));

    /// <summary>记录发送运行时排空耗时，以及未完成关闭的次数。</summary>
    public static void RecordShutdown(TimeSpan elapsed, bool incomplete)
    {
        ShutdownDuration.Record(Math.Max(0, elapsed.TotalSeconds));
        if (incomplete)
            ShutdownIncomplete.Add(1);
    }
}
