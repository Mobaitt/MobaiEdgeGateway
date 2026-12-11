// 业务说明：本宿主模块组合应用服务、基础设施和运行时，按托管生命周期启动及停止网关后台任务。
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Diagnostics;
using EdgeGateway.Application.Sending;
using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EdgeGateway.Host.Hosting;

/// <summary>
/// Web 与控制台共用的网关后台工作服务
/// 在 Generic Host 生命周期内管理采集任务的启动与停止
/// </summary>
public class GatewayWorker : BackgroundService
{
    private readonly IDataCollectionRuntime _collectionService;
    private readonly DataSendService _sendService;
    private readonly ILogger<GatewayWorker> _logger;
    private readonly object _stopSync = new();
    private Task? _stopTask;

    public GatewayWorker(
        IDataCollectionRuntime collectionService,
        DataSendService sendService,
        ILogger<GatewayWorker> logger)
    {
        _collectionService = collectionService;
        _sendService       = sendService;
        _logger            = logger;
    }

    /// <summary>初始化发送通道 → 启动所有设备采集循环</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("边缘采集网关启动");

        await _sendService.InitializeChannelsAsync(stoppingToken);
        await _collectionService.StartAllAsync(stoppingToken);

        // 阻塞等待直到收到取消信号（Ctrl+C）
        await Task.Delay(Timeout.Infinite, stoppingToken);
    }

    /// <summary>停止采集任务，释放发送资源</summary>
    public override Task StopAsync(CancellationToken cancellationToken)
    {
        Task stopTask;
        lock (_stopSync)
            stopTask = _stopTask ??= StopCoreAsync();

        return cancellationToken.CanBeCanceled
            ? stopTask.WaitAsync(cancellationToken)
            : stopTask;
    }

    private async Task StopCoreAsync()
    {
        _logger.LogInformation("网关正在关闭...");

        // 在 BackgroundService 取消采集令牌之前固定队列排空策略，避免设备 finally 抢先丢弃已接收样本。
        _collectionService.BeginShutdown();

        var hostStopped = await RunShutdownPhaseAsync(
            "宿主后台任务",
            token => base.StopAsync(token),
            TimeSpan.FromSeconds(15));
        var aggregatorStopped = await RunShutdownPhaseAsync(
            "停止周期快照触发器",
            token => _collectionService.StopAggregatorAsync(flushFinalSnapshot: false, token),
            TimeSpan.FromSeconds(10));
        var devicesStopped = await RunShutdownPhaseAsync(
            "停止设备生产者并排空原始采样",
            token => _collectionService.StopAllAsync(token, preserveSnapshotsForShutdown: true),
            TimeSpan.FromSeconds(30));

        var finalSnapshotAccepted = false;
        if (aggregatorStopped && devicesStopped)
        {
            finalSnapshotAccepted = await RunShutdownPhaseAsync(
                "提交最终快照",
                token => _collectionService.StopAggregatorAsync(flushFinalSnapshot: true, token),
                TimeSpan.FromSeconds(15));
        }
        else
        {
            _logger.LogWarning("最终快照阶段已跳过：周期聚合器或设备队列仍有未完成工作");
        }

        // 发送入口最后关闭；即使前序阶段失败，也继续清理其他可以安全停止的通道。
        var sendersStopped = await RunShutdownPhaseAsync(
            "停止发送通道并处理可靠队列",
            _ => _sendService.DisposeAllAsync(),
            TimeSpan.FromSeconds(90));

        if (hostStopped && aggregatorStopped && devicesStopped && finalSnapshotAccepted && sendersStopped)
            _logger.LogInformation("网关已完成有界关闭：设备队列已排空，最终快照已接受，发送资源已释放");
        else
            _logger.LogError("网关关闭未完全成功：宿主={HostStopped}，聚合器={AggregatorStopped}，设备={DevicesStopped}，最终快照={FinalSnapshotAccepted}，发送通道={SendersStopped}",
                hostStopped, aggregatorStopped, devicesStopped, finalSnapshotAccepted, sendersStopped);
    }

    private async Task<bool> RunShutdownPhaseAsync(string phase, Func<CancellationToken, Task> action, TimeSpan timeout)
    {
        var startedAt = Stopwatch.GetTimestamp();
        var phaseCancellation = new CancellationTokenSource();
        phaseCancellation.CancelAfter(timeout);
        Task? phaseTask = null;
        try
        {
            phaseTask = action(phaseCancellation.Token);
            await phaseTask.WaitAsync(timeout);
            GatewayInstrumentation.RecordShutdownPhase(phase, Stopwatch.GetElapsedTime(startedAt), succeeded: true);
            _logger.LogInformation("网关关闭阶段完成：{Phase}", phase);
            phaseCancellation.Dispose();
            return true;
        }
        catch (TimeoutException exception)
        {
            try
            {
                await phaseCancellation.CancelAsync();
            }
            catch (Exception cancellationException)
            {
                _logger.LogError(cancellationException, "关闭阶段取消回调失败：{Phase}", phase);
            }
            _logger.LogError(exception, "网关关闭阶段超时：{Phase}；仍运行的任务继续保留资源所有权", phase);
        }
        catch (OperationCanceledException exception) when (phaseCancellation.IsCancellationRequested)
        {
            _logger.LogError(exception, "网关关闭阶段在预算内未能完成：{Phase}", phase);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "网关关闭阶段失败：{Phase}", phase);
        }

        if (phaseTask is null || phaseTask.IsCompleted)
        {
            if (phaseTask?.IsFaulted == true)
                _logger.LogError(phaseTask.Exception, "关闭阶段在超时边界完成时报告失败：{Phase}", phase);
            phaseCancellation.Dispose();
        }
        else
        {
            // 超时只结束宿主等待。延迟完成仍由 continuation 观察异常，并在真实结束后释放阶段令牌。
            _ = phaseTask.ContinueWith(
                completed =>
                {
                    if (completed.IsFaulted)
                        _logger.LogError(completed.Exception, "超时后的网关关闭阶段最终失败：{Phase}", phase);
                    phaseCancellation.Dispose();
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        GatewayInstrumentation.RecordShutdownPhase(phase, Stopwatch.GetElapsedTime(startedAt), succeeded: false);
        return false;
    }
}
