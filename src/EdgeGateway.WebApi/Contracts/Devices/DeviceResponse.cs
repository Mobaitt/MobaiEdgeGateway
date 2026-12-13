// 业务说明：本 Web API 模块处理设备配置、运行状态与生命周期的 HTTP 边界，校验请求和访问权限后调用应用业务并返回稳定契约。
using EdgeGateway.Application.Collection.Models;

namespace EdgeGateway.WebApi.Contracts.Devices;


/// <summary>设备详情响应（完整信息，用于详情页）</summary>
public class DeviceResponse
{
    public int Id { get; set; }
    public int? ConnectionId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
    public string? Description { get; set; }

    /// <summary>协议名称（字符串，如 "Modbus"）</summary>
    public string Protocol { get; set; } = string.Empty;
    public string DriverId { get; set; } = string.Empty;

    /// <summary>协议枚举值（数字，方便前端下拉回显）</summary>
    public int ProtocolValue { get; set; }

    public string Address { get; set; } = string.Empty;
    public int? Port { get; set; }
    public string DriverConfigurationJson { get; set; } = "{}";
    public int ModbusMode { get; set; }
    public int ModbusBaudRate { get; set; }
    public int ModbusDataBits { get; set; }
    public int ModbusParity { get; set; }
    public int ModbusStopBits { get; set; }
    public bool IsEnabled { get; set; }
    public int PollingIntervalMs { get; set; }
    public bool ReconnectEnabled { get; set; }
    public int ReconnectRetryCount { get; set; }
    public int ReconnectRetryDelayMs { get; set; }
    public int ReconnectIntervalMs { get; set; }
    public int MaxConsecutiveReadFailures { get; set; }
    public int ReadFailureWindowSize { get; set; }
    public double ReadFailureRateThresholdPercent { get; set; }
    public string RuntimeStatus { get; set; } = "stopped";
    public string RuntimeStatusMessage { get; set; } = "未运行";
    public string? LastError { get; set; }
    public DateTime? LastConnectedAt { get; set; }
    public DateTime? LastReadAt { get; set; }
    public DateTime? LastFailureAt { get; set; }
    public int ConsecutiveReadFailures { get; set; }
    public double ReadFailureRatePercent { get; set; }
    public int CurrentReconnectRound { get; set; }
    public int CurrentReconnectAttempt { get; set; }
    public bool IsConnected { get; set; }
    /// <summary>采集任务结束、处理排空和逻辑会话释放的独立结果。</summary>
    public bool CollectionStopped { get; set; }
    public bool ProcessingDrained { get; set; }
    public bool SessionReleased { get; set; }
    /// <summary>逻辑会话释放后物理连接是否关闭、仍共享或被隔离。</summary>
    public string PhysicalConnectionState { get; set; } = "Unknown";
    public string[] ShutdownFailureDetails { get; set; } = [];
    /// <summary>当前设备会话的处理失败计数和最近一次脱敏摘要。</summary>
    public long TotalProcessingFailures { get; set; }
    public long ConsecutiveProcessingFailures { get; set; }
    public ProcessingFailureSummary? LastProcessingFailure { get; set; }
    public ProcessingFailureSummary[] RecentProcessingFailures { get; set; } = [];
    public int DataPointCount { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
