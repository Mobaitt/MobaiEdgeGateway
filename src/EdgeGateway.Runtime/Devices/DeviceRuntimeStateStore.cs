using System.Collections.Concurrent;

using EdgeGateway.Application.Devices.Runtime;

namespace EdgeGateway.Runtime.Devices;

public class DeviceRuntimeStateStore
{
    private readonly ConcurrentDictionary<int, RuntimeDeviceState> _deviceStates = new();

    public RuntimeDeviceSnapshot GetSnapshot(int deviceId)
    {
        if (_deviceStates.TryGetValue(deviceId, out var state))
            return state.ToSnapshot();

        return RuntimeDeviceSnapshot.Stopped();
    }

    public Dictionary<int, RuntimeDeviceSnapshot> GetAllSnapshots()
    {
        return _deviceStates.ToDictionary(pair => pair.Key, pair => pair.Value.ToSnapshot());
    }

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

    public void MarkStopped(int deviceId, string message)
    {
        if (_deviceStates.TryGetValue(deviceId, out var state))
            state.SetStatus(DeviceRuntimeStatus.Stopped, message);
    }

    public void MarkAllStopped(string message)
    {
        foreach (var state in _deviceStates.Values)
            state.SetStatus(DeviceRuntimeStatus.Stopped, message);
    }
}
