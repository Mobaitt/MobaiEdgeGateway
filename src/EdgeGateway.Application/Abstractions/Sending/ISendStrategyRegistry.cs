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
