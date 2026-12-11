using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Sending;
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
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("网关正在关闭...");

        try
        {
            // 先取消宿主工作令牌，阻止后台入口继续启动新的采集工作。
            await base.StopAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "等待网关后台工作退出时发生错误");
        }

        try
        {
            // 等待设备任务完成最终读取、断开连接和资源释放，再停止聚合及发送端。
            await _collectionService.StopAllAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "等待设备采集任务退出时发生错误");
        }

        try
        {
            await _collectionService.StopAggregatorAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "停止数据聚合器时发生错误");
        }

        try
        {
            await _sendService.DisposeAllAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "释放发送通道时发生错误");
        }

        _logger.LogInformation("网关已安全退出");
    }
}
