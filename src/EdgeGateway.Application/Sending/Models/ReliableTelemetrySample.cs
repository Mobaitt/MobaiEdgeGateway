// 业务说明：本应用模块编排发送通道的数据路由、排队与协议投递的业务流程，集中执行规则校验并通过抽象接口调用运行能力。
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Domain.DataPoints;

namespace EdgeGateway.Application.Sending.Models;

/// <summary>可靠队列只保存发送端实际需要的遥测字段，不落盘原始寄存器及设备错误明细。</summary>
public sealed class ReliableTelemetrySample
{
    public string Tag { get; set; } = string.Empty;
    public string DataPointName { get; set; } = string.Empty;
    public int DataPointId { get; set; }
    public object? Value { get; set; }
    public string? Unit { get; set; }
    public DataQuality Quality { get; set; }
    public DateTime Timestamp { get; set; }

    /// <summary>
    /// 将采集点值转换为可持久化的可靠发送样本。
    /// </summary>
    public static ReliableTelemetrySample From(CollectedData data) => new()
    {
        Tag = data.Tag,
        DataPointName = data.DataPointName,
        DataPointId = data.DataPointId,
        Value = data.Value,
        Unit = data.Unit,
        Quality = data.Quality,
        Timestamp = data.Timestamp
    };

    /// <summary>
    /// 将可靠发送样本还原为发送流程使用的采集数据。
    /// </summary>
    public CollectedData ToCollectedData() => new()
    {
        Tag = Tag,
        DataPointName = DataPointName,
        DataPointId = DataPointId,
        Value = Value,
        Unit = Unit,
        Quality = Quality,
        Timestamp = Timestamp
    };
}
