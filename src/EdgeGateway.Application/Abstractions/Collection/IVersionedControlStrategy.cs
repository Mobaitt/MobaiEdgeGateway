// 业务说明：为需要在设备通信调度点复核配置版本的协议策略提供控制写入边界，避免过期命令写入已重载设备。
using EdgeGateway.Domain.DataPoints;

namespace EdgeGateway.Application.Abstractions.Collection;

/// <summary>支持在实际物理写入前校验连接配置版本的控制策略。</summary>
public interface IVersionedControlStrategy
{
    Task<object?> WriteAsync(DataPoint dataPoint, object? value, int expectedConnectionVersion, CancellationToken cancellationToken = default);
}
