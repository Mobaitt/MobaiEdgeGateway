// 业务说明：记录每条点位控制命令从登记、写入到回读确认的最终状态，进程重启时可识别未确认命令。
namespace EdgeGateway.Domain.DataPoints;

/// <summary>表示一条持久化的设备控制审计记录。</summary>
public sealed class ControlCommandAudit
{
    /// <summary>由调用方提供或服务端生成的稳定命令编号。</summary>
    public string CommandId { get; set; } = string.Empty;

    /// <summary>命令所属网关，用于多网关共享审计库时隔离状态查询。</summary>
    public string? GatewayId { get; set; }

    /// <summary>命令所属设备和点位，用于审计追溯。</summary>
    public int DeviceId { get; set; }
    public int DataPointId { get; set; }
    public string Tag { get; set; } = string.Empty;

    /// <summary>从认证主体读取的调用者标识，不接受请求体覆盖。</summary>
    public string Actor { get; set; } = string.Empty;

    /// <summary>规范化请求指纹，防止同一命令编号被用于不同目标或值。</summary>
    public string RequestFingerprint { get; set; } = string.Empty;

    /// <summary>控制目标配置指纹和原始目标值 JSON，便于追溯命令对应的现场配置版本。</summary>
    public string? TargetFingerprint { get; set; }
    public string? TargetValueJson { get; set; }

    /// <summary>Writing、Confirmed、Mismatch、Unknown 或 Rejected。</summary>
    public string Status { get; set; } = "Writing";

    /// <summary>仅在回读确认后保存实际原始值。</summary>
    public string? ResultValueJson { get; set; }
    public string? FailureCode { get; set; }
    public string? FailureMessage { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
