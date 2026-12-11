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
