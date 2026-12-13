// 业务说明：描述设备逻辑会话释放后共享物理连接的真实状态，供关闭结果和运行诊断使用。
namespace EdgeGateway.Application.Abstractions.Collection;

/// <summary>设备租约与底层共享通信资源分离后的物理连接状态。</summary>
public enum PhysicalConnectionState
{
    Unknown,
    NotOwned,
    SharedInUse,
    Closed,
    Closing,
    Quarantined
}

/// <summary>由持有可共享物理连接的采集策略报告最后一次关闭结果。</summary>
public interface IPhysicalConnectionStateProvider
{
    PhysicalConnectionState PhysicalConnectionState { get; }
}
