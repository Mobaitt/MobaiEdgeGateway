// 业务说明：本契约模块声明发送通道的数据路由、排队与协议投递所依赖的接口边界，使应用业务不直接依赖具体协议或存储实现。
using EdgeGateway.Domain.Channels;

namespace EdgeGateway.Application.Abstractions.Sending;

/// <summary>
/// 发送策略注册器接口
/// </summary>
public interface ISendStrategyRegistry
{
    
    /// <summary>
    /// 根据协议解析对应的发送策略实例
    /// </summary>
    ISendStrategy Resolve(SendProtocol protocol);
}
