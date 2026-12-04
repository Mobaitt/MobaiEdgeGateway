namespace EdgeGateway.WebApi.Contracts.DataPoints;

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
