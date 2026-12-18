// 业务说明：本宿主模块组合应用服务、基础设施和运行时，按托管生命周期启动及停止网关后台任务。
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Common.Concurrency;
using EdgeGateway.Application.Configuration;
using EdgeGateway.Application.Diagnostics;
using EdgeGateway.Application.Devices;
using EdgeGateway.Application.Sending;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EdgeGateway.Host.Hosting;

/// <summary>Web 与控制台共用的网关后台工作服务，在 Generic Host 生命周期内管理采集任务。</summary>
public sealed class GatewayWorker : BackgroundService
{
    private static readonly TimeSpan HostStopCap = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan AggregatorStopCap = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DeviceStopCap = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FinalSnapshotCap = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan SenderStopCap = TimeSpan.FromSeconds(90);

    private readonly IDataCollectionRuntime _collectionService;
    private readonly DataSendService _sendService;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<GatewayWorker> _logger;
    private readonly TimeSpan _shutdownBudget;
    private readonly object _stopSync = new();
    private Task? _stopTask;

    public GatewayWorker(
        IDataCollectionRuntime collectionService,
        DataSendService sendService,
        IServiceScopeFactory scopeFactory,
        IOptions<GatewayOptions> options,
        ILogger<GatewayWorker> logger)
    {
        _collectionService = collectionService;
        _sendService = sendService;
        _scopeFactory = scopeFactory;
        _logger = logger;
        _shutdownBudget = TimeSpan.FromSeconds(Math.Clamp(options.Value.Shutdown.TotalTimeoutSeconds, 1, 3600));
    }

    /// <summary>初始化发送通道，然后启动所有设备采集循环。</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("边缘采集网关启动");
        await _sendService.InitializeChannelsAsync(stoppingToken);
        await _collectionService.StartAllAsync(stoppingToken);
        using var recoveryTimer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await recoveryTimer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                // 通道配置已提交但运行时/独立队列应用失败时，后台按持久化记录重试恢复。
                await using var scope = _scopeFactory.CreateAsyncScope();
                var management = scope.ServiceProvider.GetRequiredService<DeviceManagementService>();
                await management.RecoverPendingChannelOperationsAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "周期恢复待应用的发送通道变更失败；下一个周期会继续尝试");
            }
        }
    }

    /// <summary>建立关闭屏障，并在同一个总预算内停止采集、排空数据和释放发送资源。</summary>
    public override Task StopAsync(CancellationToken cancellationToken)
    {
        Task stopTask;
        lock (_stopSync)
            stopTask = _stopTask ??= StopCoreAsync(cancellationToken);

        // 每个调用者只取消自己的等待；共享关闭任务继续按总预算清理资源。
        return cancellationToken.CanBeCanceled ? stopTask.WaitAsync(cancellationToken) : stopTask;
    }

    private async Task StopCoreAsync(CancellationToken hostCancellationToken)
    {
        var startedAt = Stopwatch.GetTimestamp();
        var deadline = new ShutdownDeadline(_shutdownBudget);
        var hostCancellationObserved = hostCancellationToken.IsCancellationRequested;
        var phaseResults = new List<ShutdownPhaseResult>(5);

        _logger.LogInformation("网关正在关闭；总预算={ShutdownBudgetSeconds}s", _shutdownBudget.TotalSeconds);
        // 在 BackgroundService 取消采集令牌之前固定排空策略，避免设备 finally 丢弃已接受样本。
        _collectionService.BeginShutdown();

        var hostStopped = await RunShutdownPhaseAsync(
            "宿主后台任务", token => base.StopAsync(token), HostStopCap,
            deadline, hostCancellationToken, () => hostCancellationObserved, value => hostCancellationObserved = value, phaseResults);
        var aggregatorStopped = await RunShutdownPhaseAsync(
            "停止周期快照触发器", token => _collectionService.StopAggregatorAsync(flushFinalSnapshot: false, token), AggregatorStopCap,
            deadline, hostCancellationToken, () => hostCancellationObserved, value => hostCancellationObserved = value, phaseResults);
        var devicesStopped = await RunShutdownPhaseAsync(
            "停止设备生产者并排空原始采样", _ => _collectionService.StopAllAsync(CancellationToken.None, preserveSnapshotsForShutdown: true, shutdownDeadline: deadline), DeviceStopCap,
            deadline, hostCancellationToken, () => hostCancellationObserved, value => hostCancellationObserved = value, phaseResults);

        var finalSnapshotAccepted = false;
        if (aggregatorStopped && devicesStopped)
        {
            finalSnapshotAccepted = await RunShutdownPhaseAsync(
                "提交最终快照", token => _collectionService.StopAggregatorAsync(flushFinalSnapshot: true, token), FinalSnapshotCap,
                deadline, hostCancellationToken, () => hostCancellationObserved, value => hostCancellationObserved = value, phaseResults);
        }
        else
        {
            RecordSkippedPhase("提交最终快照", deadline, phaseResults, "前置阶段未完成");
        }

        // 发送入口最后关闭；前序失败时仍尝试在剩余总预算内释放独立资源。
        var sendersStopped = await RunShutdownPhaseAsync(
            "停止发送通道并处理可靠队列", _ => _sendService.DisposeAllAsync(deadline, CancellationToken.None), SenderStopCap,
            deadline, hostCancellationToken, () => hostCancellationObserved, value => hostCancellationObserved = value, phaseResults);

        var deviceStatuses = _collectionService.GetAllDeviceRuntimeStatuses();
        var unfinishedDeviceCount = deviceStatuses.Count(pair =>
            !pair.Value.CollectionStopped ||
            !pair.Value.ProcessingDrained ||
            !pair.Value.SessionReleased ||
            pair.Value.PhysicalConnectionState is PhysicalConnectionState.Closing or PhysicalConnectionState.Quarantined);
        var activeChannelCount = _sendService.ActiveChannelRuntimeCount;
        EdgeGateway.Application.Sending.Models.ReliableQueueStatistics? queueStatistics = null;
        try
        {
            var remaining = deadline.Remaining;
            if (remaining > TimeSpan.Zero)
            {
                using var diagnosticsTimeout = new CancellationTokenSource(remaining);
                queueStatistics = await _sendService.GetReliableQueueStatisticsAsync(diagnosticsTimeout.Token)
                    .WaitAsync(diagnosticsTimeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "网关关停报告无法在剩余预算内读取可靠队列积压；相关统计标记为未知");
        }

        var allRequiredPhasesSucceeded = hostStopped && aggregatorStopped && devicesStopped && finalSnapshotAccepted && sendersStopped;
        var shutdownStateComplete = unfinishedDeviceCount == 0 && activeChannelCount == 0 && queueStatistics is not null;
        var incomplete = !allRequiredPhasesSucceeded || !shutdownStateComplete || hostCancellationObserved;
        GatewayInstrumentation.RecordShutdown(Stopwatch.GetElapsedTime(startedAt), incomplete);

        foreach (var result in phaseResults)
            _logger.LogInformation("网关关闭阶段结果：{Phase}={Outcome}，耗时={ElapsedMs}ms，阶段后剩余预算={RemainingMs}ms",
                result.Phase, result.Outcome, result.Elapsed.TotalMilliseconds, result.Remaining.TotalMilliseconds);

        var queueBacklog = queueStatistics is null
            ? "未知"
            : $"待发送={queueStatistics.PendingCount}，发送中={queueStatistics.SendingCount}，重试={queueStatistics.RetryCount}";
        _logger.LogInformation(
            "网关关停残留汇总：未完成设备={UnfinishedDeviceCount}，仍持有 Runtime 的发送通道={ActiveChannelCount}，可靠队列积压={QueueBacklog}，未处理或拒绝样本数=未知",
            unfinishedDeviceCount, activeChannelCount, queueBacklog);

        if (!incomplete)
            _logger.LogInformation("网关有界关闭完成；所有必需阶段已完成，剩余预算={RemainingMs}ms", deadline.Remaining.TotalMilliseconds);
        else
            _logger.LogError("网关关闭未完全成功：宿主={HostStopped}，聚合器={AggregatorStopped}，设备={DevicesStopped}，最终快照={FinalSnapshotAccepted}，发送通道={SendersStopped}，宿主取消={HostCancelled}，剩余预算={RemainingMs}ms",
                hostStopped, aggregatorStopped, devicesStopped, finalSnapshotAccepted, sendersStopped, hostCancellationObserved, deadline.Remaining.TotalMilliseconds);
    }

    private async Task<bool> RunShutdownPhaseAsync(
        string phase,
        Func<CancellationToken, Task> action,
        TimeSpan phaseCap,
        ShutdownDeadline deadline,
        CancellationToken hostCancellationToken,
        Func<bool> isHostCancellationObserved,
        Action<bool> setHostCancellationObserved,
        ICollection<ShutdownPhaseResult> results)
    {
        var startedAt = Stopwatch.GetTimestamp();
        var remaining = deadline.Remaining;
        if (remaining <= TimeSpan.Zero)
        {
            RecordSkippedPhase(phase, deadline, results, "全局关停预算已耗尽");
            return false;
        }

        var waitBudget = deadline.Limit(phaseCap);
        using var phaseTimeout = new CancellationTokenSource(waitBudget);
        var useHostCancellation = !isHostCancellationObserved();
        if (useHostCancellation && hostCancellationToken.IsCancellationRequested)
        {
            setHostCancellationObserved(true);
            useHostCancellation = false;
            _logger.LogError("宿主停止令牌已取消；后续必要清理仍在网关剩余预算内继续");
        }

        using var linkedCancellation = useHostCancellation
            ? CancellationTokenSource.CreateLinkedTokenSource(phaseTimeout.Token, hostCancellationToken)
            : CancellationTokenSource.CreateLinkedTokenSource(phaseTimeout.Token);
        Task? phaseTask = null;
        string outcome;
        try
        {
            phaseTask = action(linkedCancellation.Token);
            await phaseTask.WaitAsync(linkedCancellation.Token);
            outcome = "Completed";
            _logger.LogInformation("网关关闭阶段完成：{Phase}", phase);
        }
        catch (OperationCanceledException exception) when (hostCancellationToken.IsCancellationRequested && useHostCancellation)
        {
            outcome = "Cancelled";
            setHostCancellationObserved(true);
            _logger.LogError(exception, "宿主停止令牌提前取消关闭阶段：{Phase}；仍运行的任务继续保留资源所有权", phase);
        }
        catch (OperationCanceledException exception) when (phaseTimeout.IsCancellationRequested)
        {
            outcome = "TimedOut";
            _logger.LogError(exception, "网关关闭阶段达到阶段或全局预算：{Phase}，阶段预算={PhaseBudgetMs}ms", phase, waitBudget.TotalMilliseconds);
        }
        catch (TimeoutException exception)
        {
            outcome = "TimedOut";
            _logger.LogError(exception, "网关关闭阶段报告超时：{Phase}", phase);
        }
        catch (Exception exception)
        {
            outcome = "Failed";
            _logger.LogError(exception, "网关关闭阶段失败：{Phase}", phase);
        }

        var elapsed = Stopwatch.GetElapsedTime(startedAt);
        var remainingAfter = deadline.Remaining;
        GatewayInstrumentation.RecordShutdownPhase(phase, elapsed, outcome.ToLowerInvariant());
        results.Add(new ShutdownPhaseResult(phase, outcome, elapsed, remainingAfter));

        if (phaseTask is null || phaseTask.IsCompleted)
        {
            if (phaseTask?.IsFaulted == true)
                _logger.LogError(phaseTask.Exception, "关闭阶段在等待结束边界报告失败：{Phase}", phase);
        }
        else
        {
            // 超时或宿主取消只结束本阶段等待；后台任务继续持有其连接、许可和存储资源。
            _ = phaseTask.ContinueWith(
                completed =>
                {
                    if (completed.IsFaulted)
                        _logger.LogError(completed.Exception, "超时后的网关关闭阶段最终失败：{Phase}", phase);
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        return outcome == "Completed";
    }

    private void RecordSkippedPhase(string phase, ShutdownDeadline deadline, ICollection<ShutdownPhaseResult> results, string reason)
    {
        GatewayInstrumentation.RecordShutdownPhase(phase, TimeSpan.Zero, "skipped");
        results.Add(new ShutdownPhaseResult(phase, "Skipped", TimeSpan.Zero, deadline.Remaining));
        _logger.LogWarning("网关关闭阶段已跳过：{Phase}；原因={Reason}，剩余预算={RemainingMs}ms", phase, reason, deadline.Remaining.TotalMilliseconds);
    }

    private sealed record ShutdownPhaseResult(string Phase, string Outcome, TimeSpan Elapsed, TimeSpan Remaining);
}
