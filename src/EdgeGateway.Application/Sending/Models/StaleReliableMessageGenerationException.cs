// 业务说明：拒绝把旧路由周期采集的数据写入当前通道的可靠队列。
namespace EdgeGateway.Application.Sending.Models;

/// <summary>可靠消息携带的通道版本或代际已不是当前激活路由时抛出。</summary>
public sealed class StaleReliableMessageGenerationException : InvalidOperationException
{
    public StaleReliableMessageGenerationException(int channelId, string messageVersion, long messageGeneration)
        : base($"通道 {channelId} 的可靠消息属于过期路由（版本 {messageVersion}，代际 {messageGeneration}），未写入队列。")
    {
        ChannelId = channelId;
        MessageVersion = messageVersion;
        MessageGeneration = messageGeneration;
    }

    public int ChannelId { get; }
    public string MessageVersion { get; }
    public long MessageGeneration { get; }
}
