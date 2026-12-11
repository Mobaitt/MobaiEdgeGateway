// 业务说明：本运行时模块负责设备采集、数据处理与实时快照的调度和状态维护，协调异步任务并保证配置变更与设备生命周期一致。
using EdgeGateway.Application.Collection.Models;

namespace EdgeGateway.Runtime.Collection.Processing;
/// <summary>
/// 标记原始样本在处理流程中的结果，例如已发布、已忽略或处理失败。
/// </summary>

internal enum DataProcessingDisposition
{
    Accepted,
    Rejected,
    Failed
}
/// <summary>
/// 承载设备采集、数据处理与实时快照操作的结果及状态，使调用方能够区分成功、拒绝和可恢复失败。
/// </summary>

internal sealed record DataProcessingResult(
    DataProcessingDisposition Disposition,
    object? Value,
    DataQuality Quality,
    string? ErrorMessage,
    Exception? Exception = null);
