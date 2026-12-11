using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Devices.Runtime;
using EdgeGateway.Domain.DataPoints;

namespace EdgeGateway.Application.Abstractions.Collection;

/// <summary>Application-facing port for device collection runtime operations.</summary>
public interface IDataCollectionRuntime
{
    RuntimeDeviceSnapshot GetDeviceRuntimeStatus(int deviceId);
    Dictionary<int, RuntimeDeviceSnapshot> GetAllDeviceRuntimeStatuses();
    bool IsDeviceCollecting(int deviceId);
    Task StartAggregatorAsync(CancellationToken cancellationToken);
    List<CollectedData> GetDeviceSnapshotData(int deviceId);
    List<CollectedData> GetDeviceRealtimeData(int deviceId);
    Task OverrideDataPointValueAsync(
        DataPoint dataPoint,
        object? value,
        string deviceCode,
        DataQuality? quality = null);
    Task StartAllAsync(CancellationToken cancellationToken);
    Task StopDeviceAsync(int deviceId, CancellationToken cancellationToken = default);
    Task StopAllAsync(CancellationToken cancellationToken = default);
    Task ReloadDeviceAsync(int deviceId, CancellationToken cancellationToken);
    Task RefreshDeviceDataPointsAsync(int deviceId, CancellationToken cancellationToken = default);
    Task StopAggregatorAsync();
    Task StartDeviceTaskByIdAsync(int deviceId, CancellationToken cancellationToken = default);
}
