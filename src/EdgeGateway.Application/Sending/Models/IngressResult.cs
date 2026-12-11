// 业务说明：记录遥测快照进入单个发送通道时的接受结果，供采集端识别持久化成功、最新值合并和拒绝原因。
namespace EdgeGateway.Application.Sending.Models;

/// <summary>发送通道对本次遥测快照的接受状态。</summary>
public enum IngressStatus
{
    Accepted,
    Coalesced,
    Skipped,
    Rejected,
    NotRunning
}

/// <summary>描述单个通道是否接受快照及可诊断的原因。</summary>
public sealed record IngressResult(int ChannelId, IngressStatus Status, string MessageId, string? Reason = null);
