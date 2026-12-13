// 业务说明：本契约模块声明发送通道的数据路由、排队与协议投递所依赖的接口边界，使应用业务不直接依赖具体协议或存储实现。
using EdgeGateway.Application.Sending.Models;
using EdgeGateway.Domain.Channels;

namespace EdgeGateway.Application.Abstractions.Sending;

/// <summary>
/// 【策略接口】数据发送策略接口
/// 每种发送方式（MQTT、HTTP、Kafka、本地文件等）实现此接口
/// 通过策略注册器根据通道的发送协议类型动态选取具体实现
/// </summary>
public interface ISendStrategy
{
    /// <summary>
    /// 该策略对应的发送协议名称标识
    /// 注册器通过此属性与 SendProtocol 枚举匹配
    /// </summary>
    string ProtocolName { get; }

    /// <summary>
    /// 准备协议配置和本地资源；不应为建立路由入口而等待远端服务可用。
    /// 远端连接按协议在发送前或后台有界重试。
    /// </summary>
    /// <param name="channel">通道配置信息（含Endpoint、ConfigJson等）</param>
    /// <param name="cancellationToken">取消令牌</param>
    Task InitializeAsync(Channel channel, CancellationToken cancellationToken = default);

    /// <summary>
    /// 将数据包发送到目标通道
    /// </summary>
    /// <param name="package">待发送的数据包（含通道配置、数据列表、映射关系）</param>
    /// <param name="cancellationToken">取消令牌</param>
    /// <returns>发送结果</returns>
    Task<SendResult> SendAsync(SendPackage package, CancellationToken cancellationToken = default);

    /// <summary>
    /// 释放通道连接资源（程序关闭时调用）
    /// </summary>
    Task DisposeAsync();
}

/// <summary>允许可靠队列在领取消息前确认传输已就绪，避免离线连接失败消耗消息投递次数。</summary>
public interface ITransportAwareSendStrategy
{
    /// <summary>尝试建立协议连接；返回 false 表示暂不可发，应稍后重试且不领取队列消息。</summary>
    Task<bool> EnsureTransportReadyAsync(CancellationToken cancellationToken = default);

    /// <summary>返回协议适配器实际观测到的传输状态，不以 Worker 存活代替远端连接状态。</summary>
    string TransportState => "Unknown";
}
