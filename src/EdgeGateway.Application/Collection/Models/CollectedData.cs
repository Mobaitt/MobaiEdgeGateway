// 业务说明：本应用模块编排设备采集、数据处理与实时快照的业务流程，集中执行规则校验并通过抽象接口调用运行能力。
using EdgeGateway.Domain.DataPoints;
namespace EdgeGateway.Application.Collection.Models;

/// <summary>
/// 单个数据点的采集结果
/// 由采集策略读取后封装返回，传递给发送服务处理
/// </summary>
public class CollectedData
{
    /// <summary>数据点 Tag（全局唯一标识，如 "Device01.Temperature"）</summary>
    public string Tag { get; set; } = string.Empty;

    /// <summary>数据点中文名称（用于发送给外部系统展示）</summary>
    public string DataPointName { get; set; } = string.Empty;

    /// <summary>数据点 ID（对应 DataPoint.Id）</summary>
    public int DataPointId { get; set; }

    /// <summary>所属设备 ID</summary>
    public int DeviceId { get; set; }

    /// <summary>所属设备名称</summary>
    public string DeviceName { get; set; } = string.Empty;

    /// <summary>采集到的值（统一用 object 存储，后续按 DataType 转换）</summary>
    public object? Value { get; set; }

    public object? RawValue { get; set; }
    public ushort[]? RawRegisters { get; set; }
    public string? ErrorMessage { get; set; }

    /// <summary>工程量单位（如 "℃"、"MPa"）</summary>
    public string? Unit { get; set; }

    /// <summary>采集质量（Good/Bad/Uncertain）</summary>
    public DataQuality Quality { get; set; } = DataQuality.Good;

    /// <summary>采集时间戳（UTC）</summary>
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;

    /// <summary>本次协议读取包含的数据点数量，用于限制规则执行。</summary>
    public int? ReadBatchSize { get; set; }
}
