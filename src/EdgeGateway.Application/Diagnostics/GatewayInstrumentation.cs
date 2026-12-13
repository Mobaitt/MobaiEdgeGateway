// 业务说明：统一记录跨采集、排队、协议和关闭流程的低基数指标，避免运行状态分散后无法关联诊断。
using System.Diagnostics.Metrics;
using System.Diagnostics;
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
    private static readonly Counter<long> RawIngressAccepted = Meter.CreateCounter<long>("gateway.raw_ingress.accepted", "{sample}");
    private static readonly Counter<long> StaleSnapshotsRejected = Meter.CreateCounter<long>("gateway.snapshot.stale_rejected", "{sample}");
    private static readonly Counter<long> ChannelQuarantined = Meter.CreateCounter<long>("gateway.send.channel.quarantined", "{channel}");
    private static readonly Counter<long> ChannelWorkerRestarts = Meter.CreateCounter<long>("gateway.send.channel.worker_restart", "{restart}");
    private static readonly Counter<long> SendTimeouts = Meter.CreateCounter<long>("gateway.send.timeout", "{send}");
    private static readonly Counter<long> ExpiredDeliveryLeases = Meter.CreateCounter<long>("gateway.delivery.lease.expired", "{message}");
    private static readonly Counter<long> LeaseConflicts = Meter.CreateCounter<long>("gateway.delivery.lease.conflict", "{message}");
    private static readonly Counter<long> QueueWriteLockTimeouts = Meter.CreateCounter<long>("gateway.queue.write_lock.timeout", "{operation}");
    private static readonly Counter<long> QueueCapacityRejections = Meter.CreateCounter<long>("gateway.queue.capacity.rejected", "{message}");
    private static readonly Counter<long> QueuePersistenceFailures = Meter.CreateCounter<long>("gateway.queue.persistence.failure", "{operation}");
    private static readonly Counter<long> ShutdownIncomplete = Meter.CreateCounter<long>("gateway.shutdown.incomplete", "{shutdown}");
    private static readonly Counter<long> ShutdownPhaseOutcomes = Meter.CreateCounter<long>("gateway.shutdown.phase", "{phase}");
    private static readonly Counter<long> ChannelGenerationTransitions = Meter.CreateCounter<long>("gateway.channel.generation.transition", "{transition}");
    private static readonly Counter<long> ConnectionCloseFaults = Meter.CreateCounter<long>("gateway.connection.close_fault", "{connection}");
    private static readonly Histogram<double> ProcessingDuration = Meter.CreateHistogram<double>("gateway.processing.duration", "s");
    private static readonly Histogram<double> ConnectionWaitDuration = Meter.CreateHistogram<double>("gateway.connection.wait.duration", "s");
    private static readonly Histogram<double> ShutdownDuration = Meter.CreateHistogram<double>("gateway.shutdown.duration", "s");
    private static readonly Histogram<double> ShutdownPhaseDuration = Meter.CreateHistogram<double>("gateway.shutdown.phase.duration", "s");
    private static readonly Histogram<double> SendPermitWaitDuration = Meter.CreateHistogram<double>("gateway.send.permit_wait.duration", "s");
    private static readonly Histogram<double> SendDuration = Meter.CreateHistogram<double>("gateway.send.duration", "s");
    private static long _queueDepth;
    private static long _rawQueueDepth;
    private static long _storageBytes;
    private static long _storageQuotaBytes;
    private static long _activeSendPermits;
    private static long _sendPermitCapacity;
    private static long _quarantinedChannels;
    private static double _longestQuarantineSeconds;
    private static double _oldestPendingAgeSeconds;

    private static readonly ObservableGauge<long> QueueDepth = Meter.CreateObservableGauge(
        "gateway.queue.depth", () => Volatile.Read(ref _queueDepth), "{message}");
    private static readonly ObservableGauge<long> RawQueueDepth = Meter.CreateObservableGauge(
        "gateway.raw_queue.depth", () => Volatile.Read(ref _rawQueueDepth), "{sample}");
    private static readonly ObservableGauge<double> OldestPendingAge = Meter.CreateObservableGauge(
        "gateway.queue.oldest_age", () => Volatile.Read(ref _oldestPendingAgeSeconds), "s");
    private static readonly ObservableGauge<long> StorageBytes = Meter.CreateObservableGauge(
        "gateway.storage.bytes", () => Volatile.Read(ref _storageBytes), "By");
    private static readonly ObservableGauge<long> StorageQuota = Meter.CreateObservableGauge(
        "gateway.storage.quota", () => Volatile.Read(ref _storageQuotaBytes), "By");
    private static readonly ObservableGauge<long> ActiveSendPermits = Meter.CreateObservableGauge(
        "gateway.send.permits.active", () => Volatile.Read(ref _activeSendPermits), "{permit}");
    private static readonly ObservableGauge<long> SendPermitCapacity = Meter.CreateObservableGauge(
        "gateway.send.permits.capacity", () => Volatile.Read(ref _sendPermitCapacity), "{permit}");
    private static readonly ObservableGauge<long> QuarantinedChannelCount = Meter.CreateObservableGauge(
        "gateway.send.channels.quarantined", () => Volatile.Read(ref _quarantinedChannels), "{channel}");
    private static readonly ObservableGauge<double> LongestQuarantineDuration = Meter.CreateObservableGauge(
        "gateway.send.channel.quarantine.longest", () => Volatile.Read(ref _longestQuarantineSeconds), "s");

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

    /// <summary>记录采样进入和离开有界设备队列的数量及当前待处理深度。</summary>
    public static void RecordRawQueueDepthAdded() => Interlocked.Increment(ref _rawQueueDepth);
    public static void RecordRawSampleAccepted() => RawIngressAccepted.Add(1);

    public static void RecordRawSampleDequeued()
    {
        if (Interlocked.Decrement(ref _rawQueueDepth) < 0)
            Interlocked.Exchange(ref _rawQueueDepth, 0);
    }

    /// <summary>记录因会话、配置或采样顺序过旧而被拒绝发布的快照。</summary>
    public static void RecordStaleSnapshotRejected() => StaleSnapshotsRejected.Add(1);

    /// <summary>记录通道进入隔离，并增加当前仍被隔离的通道数。</summary>
    public static void RecordChannelQuarantined()
    {
        ChannelQuarantined.Add(1);
        Interlocked.Increment(ref _quarantinedChannels);
    }

    /// <summary>记录发送 Worker 发生异常退出并启动恢复流程。</summary>
    public static void RecordChannelWorkerRestart() => ChannelWorkerRestarts.Add(1);

    /// <summary>实际资源清理成功后结束隔离并更新最长隔离时长。</summary>
    public static void RecordChannelQuarantineRecovered(TimeSpan elapsed)
    {
        if (Interlocked.Decrement(ref _quarantinedChannels) < 0)
            Interlocked.Exchange(ref _quarantinedChannels, 0);

        var seconds = Math.Max(0, elapsed.TotalSeconds);
        var current = Volatile.Read(ref _longestQuarantineSeconds);
        while (seconds > current)
        {
            var observed = Interlocked.CompareExchange(ref _longestQuarantineSeconds, seconds, current);
            if (observed == current)
                break;
            current = observed;
        }
    }

    /// <summary>记录旧租约无法确认、重试或终结当前消息的冲突。</summary>
    public static void RecordLeaseConflict() => LeaseConflicts.Add(1);

    /// <summary>记录发送任务等待全局并发许可的耗时。</summary>
    public static void RecordSendPermitWait(TimeSpan elapsed) =>
        SendPermitWaitDuration.Record(Math.Max(0, elapsed.TotalSeconds));

    /// <summary>按实际 SemaphoreSlim 许可持有区间观测发送占用，并累计驱动超时。</summary>
    public static void RecordSendPermitAcquired() => Interlocked.Increment(ref _activeSendPermits);
    public static void RecordSendPermitCapacity(long capacity) => Volatile.Write(ref _sendPermitCapacity, Math.Max(0, capacity));
    public static void RecordSendPermitReleased()
    {
        if (Interlocked.Decrement(ref _activeSendPermits) < 0)
            Interlocked.Exchange(ref _activeSendPermits, 0);
    }
    public static void RecordSendTimeout() => SendTimeouts.Add(1);
    /// <summary>记录真实发送任务从调用到底层 Task 退出的持续时间。</summary>
    public static void RecordSendDuration(TimeSpan elapsed) => SendDuration.Record(Math.Max(0, elapsed.TotalSeconds));
    /// <summary>记录领取阶段发现已到期的发送租约数量。</summary>
    public static void RecordDeliveryLeaseExpired(long count)
    {
        if (count > 0)
            ExpiredDeliveryLeases.Add(count);
    }

    /// <summary>记录共享物理连接等待时间。</summary>
    public static void RecordConnectionWait(TimeSpan elapsed) =>
        ConnectionWaitDuration.Record(Math.Max(0, elapsed.TotalSeconds));

    /// <summary>记录低基数通道代际变化和物理连接关闭隔离事件。</summary>
    public static void RecordChannelGenerationTransition() => ChannelGenerationTransitions.Add(1);
    public static void RecordConnectionCloseFault() => ConnectionCloseFaults.Add(1);
    /// <summary>记录可靠队列写锁等待超时，避免内部或数据库竞争被误认为接受成功。</summary>
    public static void RecordQueueWriteLockTimeout() => QueueWriteLockTimeouts.Add(1);

    /// <summary>区分可靠队列达到配置配额或系统磁盘余量不足的明确拒绝。</summary>
    public static void RecordQueueCapacityRejection(string reason) =>
        QueueCapacityRejections.Add(1, new KeyValuePair<string, object?>("reason", reason));

    /// <summary>记录 SQLite 持久化失败；调用方必须拒绝消息，不能返回可靠接受。</summary>
    public static void RecordQueuePersistenceFailure() => QueuePersistenceFailures.Add(1);

    /// <summary>记录固定关闭阶段的结果和耗时，便于区分失败阶段与整体关闭时长。</summary>
    public static void RecordShutdownPhase(string phase, TimeSpan elapsed, string outcome)
    {
        var tags = new TagList { { "phase", phase }, { "outcome", outcome } };
        ShutdownPhaseOutcomes.Add(1, tags);
        ShutdownPhaseDuration.Record(Math.Max(0, elapsed.TotalSeconds), tags);
    }

    /// <summary>记录发送运行时排空耗时，以及未完成关闭的次数。</summary>
    public static void RecordShutdown(TimeSpan elapsed, bool incomplete)
    {
        ShutdownDuration.Record(Math.Max(0, elapsed.TotalSeconds));
        if (incomplete)
            ShutdownIncomplete.Add(1);
    }
}
