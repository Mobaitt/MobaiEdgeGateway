// 业务说明：保存点位规则与样本处理失败的轻量诊断信息，不包含采样负载或异常堆栈。
namespace EdgeGateway.Application.Collection.Models;

/// <summary>设备采样处理失败的脱敏摘要。</summary>
public sealed record ProcessingFailureSummary(DateTimeOffset Timestamp, string ErrorType, string Message);
