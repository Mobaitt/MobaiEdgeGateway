// 业务说明：本 Web API 模块处理点位配置、实时值、诊断与控制的 HTTP 边界，校验请求和访问权限后调用应用业务并返回稳定契约。
namespace EdgeGateway.WebApi.Contracts.DataPoints;
/// <summary>
/// 定义点位配置、实时值、诊断与控制操作的响应数据契约，向调用方呈现稳定且与内部实体解耦的结果。
/// </summary>

public sealed class DataPointDiagnosticResponse
{
    public int DataPointId { get; init; }
    public string Tag { get; init; } = "";
    public string Address { get; init; } = "";
    public string DataType { get; init; } = "";
    public string? ByteOrder { get; init; }
    public int? FunctionCode { get; init; }
    public int? RegisterOffset { get; init; }
    public int? BitIndex { get; init; }
    public int? SlaveId { get; init; }
    public ushort[]? Registers { get; init; }
    public string[]? RegistersHex { get; init; }
    public object? RawValue { get; init; }
    public object? Value { get; init; }
    public double Scale { get; init; }
    public double Offset { get; init; }
    public string Quality { get; init; } = "";
    public string? ErrorMessage { get; init; }
    public DateTime Timestamp { get; init; }
    public double DurationMs { get; init; }
}
