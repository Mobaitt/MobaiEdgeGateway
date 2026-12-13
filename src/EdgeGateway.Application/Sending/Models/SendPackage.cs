// 业务说明：本应用模块编排发送通道的数据路由、排队与协议投递的业务流程，集中执行规则校验并通过抽象接口调用运行能力。
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Sending;
using EdgeGateway.Domain.Channels;

namespace EdgeGateway.Application.Sending.Models;

/// <summary>
/// 发送数据包
/// 封装了本次需要发送的采集数据及目标通道配置信息
/// 由发送服务（DataSendService）构建后传递给具体发送策略
/// </summary>
public class SendPackage
{
    /// <summary>投递标识；可靠模式下用于接收端去重。</summary>
    public string MessageId { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>构造此路由快照时的通道配置指纹，禁止在入队时改绑到新配置。</summary>
    public string ChannelVersion { get; set; } = string.Empty;

    /// <summary>构造此路由快照时的持久配置代际，用于隔离 A→B→A 旧路由。</summary>
    public long ChannelGeneration { get; set; }

    /// <summary>目标发送通道配置</summary>
    public Channel Channel { get; set; } = null!;

    /// <summary>本次需要通过该通道发送的采集数据列表</summary>
    public IEnumerable<CollectedData> DataList { get; set; } = Enumerable.Empty<CollectedData>();

    /// <summary>
    /// 数据点与通道的映射配置（含别名等信息）
    /// 发送策略通过映射表将数据点Tag转换为目标系统要求的字段名
    /// </summary>
    public IEnumerable<ChannelDataPointMapping> Mappings { get; set; } = Enumerable.Empty<ChannelDataPointMapping>();
}
