// 业务说明：本应用模块编排设备采集、数据处理与实时快照的业务流程，集中执行规则校验并通过抽象接口调用运行能力。
namespace EdgeGateway.Application.Collection.Models;

/// <summary>
/// 带时间戳的数据包装（支持缓存过期机制）
/// </summary>
public class TimestampedData
{
    public CollectedData Data { get; set; } = null!;
    public DateTime LastUpdateTime { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// 检查数据是否已过期（超过 30 秒没有更新）
    /// </summary>
    public bool IsExpired(TimeSpan expiration, DateTime? now = null)
    {
        return LastUpdateTime == DateTime.MinValue ||
               ((now ?? DateTime.UtcNow) - LastUpdateTime) > expiration;
    }
}