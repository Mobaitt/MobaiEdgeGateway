// 业务说明：记录通道配置已提交但运行时或独立可靠队列尚未完成的变更，供进程重启后按持久配置恢复。
namespace EdgeGateway.Domain.Channels;

/// <summary>通道变更的持久化恢复记录；只保存不可逆摘要，不复制连接密钥。</summary>
public sealed class ChannelConfigurationOperation
{
    public const string PendingApplyStatus = "PendingApply";
    public const string RetryWaitingStatus = "RetryWaiting";
    public const string AppliedStatus = "Applied";
    public const string SupersededStatus = "Superseded";
    public const string NeedsAttentionStatus = "NeedsAttention";

    public string OperationId { get; set; } = Guid.NewGuid().ToString("N");
    public int ChannelId { get; set; }
    /// <summary>同一通道单调递增的持久操作代际，阻止较旧恢复任务作用于新配置。</summary>
    public long TargetRevision { get; set; }
    public string OperationType { get; set; } = "Update";
    public string? OldFingerprint { get; set; }
    public string? NewFingerprint { get; set; }
    public string Status { get; set; } = PendingApplyStatus;
    public int Attempts { get; set; }
    /// <summary>当前自动退避周期内连续失败次数；人工重试通过版本校验后从零开始。</summary>
    public int FailureStreak { get; set; }
    public string? LastFailure { get; set; }
    public DateTime? NextAttemptAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
