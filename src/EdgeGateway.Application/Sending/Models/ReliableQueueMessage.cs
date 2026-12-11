namespace EdgeGateway.Application.Sending.Models;

/// <summary>队列中的不可变遥测负载及投递状态。</summary>
public sealed class ReliableQueueMessage
{
    public string MessageId { get; set; } = Guid.NewGuid().ToString("N");
    public int ChannelId { get; set; }
    public string ChannelVersion { get; set; } = string.Empty;
    public string Payload { get; set; } = string.Empty;
    public int RetryCount { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public DateTimeOffset? NextRetryAt { get; set; }
    public string Status { get; set; } = "Pending";
    public string? LastError { get; set; }
}

public sealed record ReliableQueueStatistics(
    long PendingCount,
    long SendingCount,
    long RetryCount,
    long DeadLetterCount,
    long PayloadBytes);
