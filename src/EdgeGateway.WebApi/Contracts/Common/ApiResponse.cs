// 业务说明：统一管理 API 成功或失败时的响应外壳，保持业务消息、数据内容和错误信息格式一致。
namespace EdgeGateway.WebApi.Contracts.Common;

/// <summary>
/// API统一响应格式（泛型版，含数据）
/// 所有接口均返回此结构，前端通过 success 字段判断业务结果
/// </summary>
public class ApiResponse<T>
{
    /// <summary>是否成功</summary>
    public bool Success { get; set; }

    /// <summary>业务提示信息</summary>
    public string Message { get; set; } = string.Empty;
    public string? ErrorCode { get; set; }
    public string? TraceId { get; set; }
    /// <summary>业务失败时携带可核对的现场证据；常规错误不包含额外数据。</summary>
    public object? ErrorDetails { get; set; }

    /// <summary>响应数据（失败时为 null）</summary>
    public T? Data { get; set; }

    /// <summary>响应时间戳（Unix毫秒）</summary>
    public long Timestamp { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>
    /// 构造表示业务请求成功的统一 API 响应。
    /// </summary>
    public static ApiResponse<T> Ok(T data, string message = "操作成功") =>
        new() { Success = true, Message = message, Data = data };

    /// <summary>
    /// 构造包含业务错误说明的统一 API 响应。
    /// </summary>
    public static ApiResponse<T> Fail(string message) =>
        new() { Success = false, Message = message };
}
