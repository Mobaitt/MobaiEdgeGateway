// 业务说明：统一不返回业务载荷的管理 API 响应格式，用于删除、启停等仅反馈执行结果的操作。
namespace EdgeGateway.WebApi.Contracts.Common;

/// <summary>
/// API统一响应格式（无数据版）
/// 用于只需告知成功/失败而无返回数据的操作（如删除、更新、启停）
/// </summary>
public class ApiResponse : ApiResponse<object>
{
    /// <summary>
    /// 构造表示业务请求成功的统一 API 响应。
    /// </summary>
    public static ApiResponse Ok(string message = "操作成功") =>
        new() { Success = true, Message = message };

    /// <summary>
    /// 构造包含业务错误说明的统一 API 响应。
    /// </summary>
    public new static ApiResponse Fail(string message) =>
        new() { Success = false, Message = message };
}
