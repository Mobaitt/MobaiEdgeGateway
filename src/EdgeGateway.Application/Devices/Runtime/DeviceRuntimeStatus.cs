using System.Collections.Concurrent;

namespace EdgeGateway.Application.Devices.Runtime;

public static class DeviceRuntimeStatus
{
    public const string Stopped = "stopped";
    public const string Running = "running";
    public const string Reconnecting = "reconnecting";
    public const string Warning = "warning";
    public const string Error = "error";
}
