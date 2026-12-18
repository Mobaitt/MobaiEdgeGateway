// 业务说明：本契约模块声明设备采集、数据处理与实时快照所依赖的接口边界，使应用业务不直接依赖具体协议或存储实现。
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Common.Concurrency;
using EdgeGateway.Application.Devices.Runtime;
using EdgeGateway.Domain.DataPoints;

namespace EdgeGateway.Application.Abstractions.Collection;

/// <summary>负责设备数据采集、处理和快照相关能力，并保持网关内部接口和领域语义一致。 原有设计说明：Application-facing port for device collection runtime operations.</summary>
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
        DataQuality? quality = null,
        IDisposable? controlOperation = null);
    /// <summary>将可信设备回读样本整体写入实时快照，保留原值、质量和设备采样时间。</summary>
    Task OverrideDataPointValueAsync(
        DataPoint dataPoint,
        CollectedData sample,
        string deviceCode,
        IDisposable? controlOperation = null);
    /// <summary>在设备控制开始前申请关闭屏障许可，关闭时等待该设备已受理的控制结果。</summary>
    IDisposable BeginControlOperation(int deviceId);
    /// <summary>串行申请设备控制许可，并在关闭屏障下原子登记控制操作。</summary>
    ValueTask<IDisposable> AcquireControlOperationAsync(int deviceId, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(BeginControlOperation(deviceId));
    /// <summary>关闭指定设备的新控制入口，并等待已登记控制完成后返回配置变更许可。</summary>
    ValueTask<IDisposable> BeginDeviceMutationAsync(int deviceId, CancellationToken cancellationToken = default);
    Task StartAllAsync(CancellationToken cancellationToken);
    /// <summary>先于宿主取消令牌建立关闭屏障，拒绝新的采集运行时和控制回读。</summary>
    void BeginShutdown();
    Task StopDeviceAsync(int deviceId, CancellationToken cancellationToken = default, IDisposable? mutationOperation = null);
    Task StopAllAsync(
        CancellationToken cancellationToken = default,
        bool preserveSnapshotsForShutdown = false,
        ShutdownDeadline? shutdownDeadline = null);
    Task ReloadDeviceAsync(int deviceId, CancellationToken cancellationToken, IDisposable? mutationOperation = null);
    Task RefreshDeviceDataPointsAsync(int deviceId, CancellationToken cancellationToken = default, IDisposable? mutationOperation = null);
    Task StopAggregatorAsync(bool flushFinalSnapshot = false, CancellationToken cancellationToken = default);
    Task StartDeviceTaskByIdAsync(int deviceId, CancellationToken cancellationToken = default, IDisposable? mutationOperation = null);
}
