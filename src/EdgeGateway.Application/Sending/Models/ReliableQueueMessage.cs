// 业务说明：本应用模块编排发送通道的数据路由、排队与协议投递的业务流程，集中执行规则校验并通过抽象接口调用运行能力。
namespace EdgeGateway.Application.Sending.Models;

/// <summary>队列中的不可变遥测负载及投递状态。</summary>
public sealed class ReliableQueueMessage
{
    public string MessageId { get; set; } = Guid.NewGuid().ToString("N");
    public int ChannelId { get; set; }
    public string ChannelVersion { get; set; } = string.Empty;
    /// <summary>通道配置激活代际，区分内容回滚形成的 A→B→A 配置周期。</summary>
    public long ChannelGeneration { get; set; } = 1;
    /// <summary>每次领取生成的随机租约标识，阻止过期 Worker 修改后来者的投递状态。</summary>
    public string? LeaseToken { get; set; }
    public string Payload { get; set; } = string.Empty;
    public int RetryCount { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public DateTimeOffset? NextRetryAt { get; set; }
    public string Status { get; set; } = "Pending";
    public string? LastError { get; set; }
}
/// <summary>
/// 汇总可靠发送队列的待发送、重试和失败消息数量。
/// </summary>

public sealed record ReliableQueueStatistics(
    long PendingCount,
    long SendingCount,
    long RetryCount,
    long DeadLetterCount,
    long PayloadBytes,
    long StorageBytes = 0,
    double OldestPendingAgeSeconds = 0,
    long StorageQuotaBytes = 0,
    long ExpiredCount = 0);
