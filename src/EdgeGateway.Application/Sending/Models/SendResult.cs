// 业务说明：本应用模块编排发送通道的数据路由、排队与协议投递的业务流程，集中执行规则校验并通过抽象接口调用运行能力。
namespace EdgeGateway.Application.Sending.Models;

/// <summary>
/// 发送操作结果
/// 由具体发送策略执行发送后返回，包含成功与否及错误信息
/// </summary>
public class SendResult
{
    /// <summary>是否发送成功</summary>
    public bool IsSuccess { get; set; }

    /// <summary>错误信息（仅失败时有值）</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>实际成功发送的数据条数</summary>
    public int SentCount { get; set; }

    /// <summary>实际发送失败的数据条数；用于区分广播成功数与客户端请求数。</summary>
    public int FailedCount { get; set; }

    /// <summary>失败是否代表已发生一次传输投递尝试；连接不可用等发送前故障不消耗队列重试次数。</summary>
    public bool CountsAsDeliveryAttempt { get; set; } = true;

    /// <summary>发送时间（UTC）</summary>
    public DateTime SentAt { get; set; } = DateTime.UtcNow;

    /// <summary>构建成功结果</summary>
    public static SendResult Success(int count) =>
        new() { IsSuccess = true, SentCount = count };

    /// <summary>构建失败结果</summary>
    public static SendResult Failure(string error, bool countsAsDeliveryAttempt = true) =>
        new() { IsSuccess = false, ErrorMessage = error, CountsAsDeliveryAttempt = countsAsDeliveryAttempt };
}
