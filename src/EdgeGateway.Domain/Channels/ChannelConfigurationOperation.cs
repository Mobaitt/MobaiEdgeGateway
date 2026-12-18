// 业务说明：记录通道配置已提交但运行时或独立可靠队列尚未完成的变更，供进程重启后按持久配置恢复。
namespace EdgeGateway.Domain.Channels;

/// <summary>通道变更的持久化恢复记录；只保存不可逆摘要，不复制连接密钥。</summary>
public sealed class ChannelConfigurationOperation
{
    public string OperationId { get; set; } = Guid.NewGuid().ToString("N");
    public int ChannelId { get; set; }
    public string OperationType { get; set; } = "Update";
    public string? OldFingerprint { get; set; }
    public string? NewFingerprint { get; set; }
    public string Status { get; set; } = "PendingApply";
    public int Attempts { get; set; }
    public string? LastFailure { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
