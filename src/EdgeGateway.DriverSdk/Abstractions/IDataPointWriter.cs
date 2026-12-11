// 业务说明：本契约模块声明点位配置、实时值、诊断与控制所依赖的接口边界，使应用业务不直接依赖具体协议或存储实现。
using EdgeGateway.DriverSdk.Models;

namespace EdgeGateway.DriverSdk;

/// <summary>负责点位配置、采集诊断和控制相关能力，并保持网关内部接口和领域语义一致。 原有设计说明：Optional capability for writing a target value to a configured point.</summary>
public interface IDataPointWriter
{
    Task<DriverWriteResult> WriteAsync(
        DriverDataPoint dataPoint,
        object? targetValue,
        CancellationToken cancellationToken = default);
}
