// 业务说明：本运行时模块负责设备配置、运行状态与生命周期的调度和状态维护，协调异步任务并保证配置变更与设备生命周期一致。
using System.Collections.Concurrent;

using EdgeGateway.Application.Devices.Runtime;

namespace EdgeGateway.Runtime.Devices;
/// <summary>
/// 维护设备配置、运行状态与生命周期状态的读取、更新和清理，保证数据生命周期符合设备运行规则。
/// </summary>

public class DeviceRuntimeStateStore
{
    private readonly ConcurrentDictionary<int, RuntimeDeviceState> _deviceStates = new();

    /// <summary>
    /// 读取指定设备当前运行状态的只读快照。
    /// </summary>
    public RuntimeDeviceSnapshot GetSnapshot(int deviceId)
    {
        if (_deviceStates.TryGetValue(deviceId, out var state))
            return state.ToSnapshot();

        return RuntimeDeviceSnapshot.Stopped();
    }

    /// <summary>
    /// 读取全部设备当前的运行状态快照。
    /// </summary>
    public Dictionary<int, RuntimeDeviceSnapshot> GetAllSnapshots()
    {
        return _deviceStates.ToDictionary(pair => pair.Key, pair => pair.Value.ToSnapshot());
    }

    /// <summary>
    /// 获取指定设备的运行状态对象；首次访问时创建初始状态。
    /// </summary>
    public RuntimeDeviceState GetOrAddState(int deviceId, string deviceName)
    {
        return _deviceStates.AddOrUpdate(
            deviceId,
            _ => RuntimeDeviceState.Create(deviceId, deviceName),
            (_, existing) =>
            {
                existing.DeviceName = deviceName;
                return existing;
            });
    }

    /// <summary>
    /// 将指定设备状态标记为已停止。
    /// </summary>
    public void MarkStopped(int deviceId, string message)
    {
        if (_deviceStates.TryGetValue(deviceId, out var state))
            state.SetStatus(DeviceRuntimeStatus.Stopped, message);
    }

    /// <summary>
    /// 将全部设备状态标记为已停止，通常用于宿主关闭流程。
    /// </summary>
    public void MarkAllStopped(string message)
    {
        foreach (var state in _deviceStates.Values)
            state.SetStatus(DeviceRuntimeStatus.Stopped, message);
    }
}
