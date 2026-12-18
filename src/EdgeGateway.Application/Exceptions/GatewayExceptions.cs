// 业务说明：定义网关业务流程使用的错误类别，供 API 将不存在、冲突和通信失败转换为稳定响应。
namespace EdgeGateway.Application.Exceptions;
/// <summary>
/// 表达网关设备接入、运行管理与数据服务流程中的业务错误，供上层按错误类别返回或执行恢复。
/// </summary>

public sealed class GatewayNotFoundException(string message) : KeyNotFoundException(message);
/// <summary>
/// 表达网关设备接入、运行管理与数据服务流程中的业务错误，供上层按错误类别返回或执行恢复。
/// </summary>
public sealed class GatewayConflictException(string message, Exception? inner = null) : InvalidOperationException(message, inner);

/// <summary>配置数据库仍被占用，本次保存无法完成。</summary>
public sealed class GatewayStorageBusyException(string message, Exception inner) : Exception(message, inner);

/// <summary>配置数据库发生磁盘空间、损坏或文件系统错误，与暂时性锁冲突分开处理。</summary>
public sealed class GatewayStorageFailureException(string message, string code, Exception inner) : Exception(message, inner)
{
    public string Code { get; } = code;
}

/// <summary>
/// 表达网关设备接入、运行管理与数据服务流程中的业务错误，供上层按错误类别返回或执行恢复。
/// </summary>
public class DeviceCommunicationException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>写入请求已进入设备通信阶段，但网关未能确认设备是否执行该命令。</summary>
public sealed class UnknownControlOutcomeException(string message, Exception? inner = null) : DeviceCommunicationException(message, inner);

/// <summary>设备写入已应答，但当前回读值与目标不一致，命令不能按成功处理。</summary>
/// <summary>记录可信设备回读与控制目标不一致的现场证据。</summary>
public sealed class ControlValueMismatchException(
    string message,
    object? targetRawValue = null,
    object? actualRawValue = null,
    object? actualEngineeringValue = null,
    string? unit = null,
    DateTime? readBackAt = null,
    EdgeGateway.Application.DataPoints.ControlExecutionResult? executionResult = null) : DeviceCommunicationException(message)
{
    public object? TargetRawValue { get; } = targetRawValue;
    public object? ActualRawValue { get; } = actualRawValue;
    public object? ActualEngineeringValue { get; } = actualEngineeringValue;
    public string? Unit { get; } = unit;
    public DateTime? ReadBackAt { get; } = readBackAt;
    public EdgeGateway.Application.DataPoints.ControlExecutionResult? ExecutionResult { get; } = executionResult;
}
