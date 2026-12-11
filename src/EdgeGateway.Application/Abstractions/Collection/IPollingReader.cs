// 业务说明：本契约模块声明设备采集、数据处理与实时快照所依赖的接口边界，使应用业务不直接依赖具体协议或存储实现。
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Domain.DataPoints;

namespace EdgeGateway.Application.Abstractions.Collection;

/// <summary>负责设备数据采集、处理和快照相关能力，并保持网关内部接口和领域语义一致。 原有设计说明：Batch-oriented polling contract with explicit per-cycle outcomes.</summary>
public interface IPollingReader
{
    Task<CollectionResult> ReadBatchAsync(
        IReadOnlyList<DataPoint> dataPoints,
        CancellationToken cancellationToken = default);
}
