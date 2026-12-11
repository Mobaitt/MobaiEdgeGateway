// 业务说明：本应用模块编排点位配置、实时值、诊断与控制的业务流程，集中执行规则校验并通过抽象接口调用运行能力。
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Exceptions;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using System.Diagnostics;
using System.Net.Sockets;

namespace EdgeGateway.Application.DataPoints;
/// <summary>
/// 汇总单个点位一次诊断读取的寄存器原值、解析结果、质量和错误信息。
/// </summary>

public sealed record PointReadDiagnostic(Device Device, DataPoint Point, CollectedData Sample, double DurationMs);

/// <summary>单点只读诊断，复用设备连接，但不绕过规则更新正常采集快照。</summary>
public sealed class DataPointDiagnosticService(
    IDeviceRepository devices, IDataPointRepository points,
    ICollectionStrategyRegistry strategies, IDataCollectionRuntime collection)
{
    /// <summary>
    /// 对指定设备点位执行一次读取并汇总原始寄存器、解析值和质量信息。
    /// </summary>
    public async Task<PointReadDiagnostic> ReadAsync(int deviceId, int pointId, CancellationToken cancellationToken = default)
    {
        var device = await devices.GetByIdAsync(deviceId) ?? throw new GatewayNotFoundException("设备不存在");
        var point = await points.GetByIdAsync(pointId);
        if (point == null || point.DeviceId != deviceId) throw new GatewayNotFoundException("当前设备下找不到该点位");
        var strategy = strategies.Resolve(device);
        var elapsed = Stopwatch.StartNew();
        try
        {
            await strategy.ConnectAsync(device, cancellationToken);
            var readResult = await strategy.ReadBatchCompatibleAsync([point], cancellationToken);
            var sample = readResult.Values.FirstOrDefault();
            sample ??= new CollectedData { DataPointId = point.Id, DeviceId = device.Id, Tag = point.Tag, DataPointName = point.Name,
                Quality = DataQuality.Bad, ErrorMessage = "设备未返回该点位的数据" };
            return new PointReadDiagnostic(device, point, sample, elapsed.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            throw new DeviceCommunicationException("设备通信失败，请检查地址、端口和从站配置", ex);
        }
        finally
        {
            // 正常采集任务持有连接；仅释放手动诊断临时建立的连接。
            try
            {
                if (!collection.IsDeviceCollecting(deviceId))
                    await strategy.DisconnectAsync(CancellationToken.None);
            }
            catch { /* 清理异常不能覆盖诊断结果。 */ }

            try { await strategies.ReleaseAsync(device.Protocol, device.Id, strategy); }
            catch { /* 清理异常不能覆盖诊断结果。 */ }
        }
    }
}
