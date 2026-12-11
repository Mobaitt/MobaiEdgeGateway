// 业务说明：本应用模块编排设备配置、运行状态与生命周期的业务流程，集中执行规则校验并通过抽象接口调用运行能力。
using System.Collections.Concurrent;

namespace EdgeGateway.Application.Devices.Runtime;
/// <summary>
/// 描述设备当前运行状态及最近一次采集或连接结果。
/// </summary>

public static class DeviceRuntimeStatus
{
    public const string Stopped = "stopped";
    public const string Running = "running";
    public const string Reconnecting = "reconnecting";
    public const string Warning = "warning";
    public const string Error = "error";
}
