// 业务说明：将 API 请求链路中未处理的异常记录为可追踪日志，并转换成不泄露内部堆栈的统一错误响应。
using EdgeGateway.Application.Exceptions;
using EdgeGateway.WebApi.Contracts.Common;
using System.Net;
using System.Text.Json;
using EdgeGateway.Infrastructure.Persistence.Sqlite;

namespace EdgeGateway.WebApi.Middleware;

/// <summary>
/// 全局异常处理中间件
/// 捕获所有未处理的异常，统一返回 ApiResponse 格式的错误响应
/// 避免将内部异常细节直接暴露给客户端
/// </summary>
public class GlobalExceptionMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<GlobalExceptionMiddleware> _logger;

    public GlobalExceptionMiddleware(RequestDelegate next, ILogger<GlobalExceptionMiddleware> logger)
    {
        _next   = next;
        _logger = logger;
    }

    /// <summary>
    /// 统一捕获请求处理异常并返回稳定错误响应，同时记录服务端诊断信息。
    /// </summary>
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await _next(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
        catch (Exception ex) when (!context.Response.HasStarted)
        {
            await HandleExceptionAsync(context, ex);
        }
    }

    private async Task HandleExceptionAsync(HttpContext context, Exception ex)
    {
        ex = SqliteFailureClassifier.Translate(ex);
        // 根据异常类型决定HTTP状态码
        var (statusCode, message, code) = ex switch
        {
            GatewayNotFoundException => (HttpStatusCode.NotFound, ex.Message, "NOT_FOUND"),
            GatewayConflictException => (HttpStatusCode.Conflict, ex.Message, "CONFLICT"),
            GatewayStorageBusyException => (HttpStatusCode.ServiceUnavailable, ex.Message, "DATABASE_BUSY"),
            GatewayStorageFailureException storage => ((HttpStatusCode)507, ex.Message, storage.Code),
            ControlValueMismatchException => (HttpStatusCode.Conflict, ex.Message, "CONTROL_VALUE_MISMATCH"),
            UnknownControlOutcomeException => (HttpStatusCode.BadGateway, ex.Message, "CONTROL_OUTCOME_UNKNOWN"),
            TimeoutException => (HttpStatusCode.GatewayTimeout, ex.Message, "DEVICE_TIMEOUT"),
            DeviceCommunicationException => (HttpStatusCode.BadGateway, ex.Message, "DEVICE_COMMUNICATION_ERROR"),
            FormatException => (HttpStatusCode.BadRequest, ex.Message, "VALIDATION_ERROR"),
            ArgumentException or InvalidOperationException =>
                (HttpStatusCode.BadRequest, ex.Message, "VALIDATION_ERROR"),

            KeyNotFoundException =>
                (HttpStatusCode.NotFound, ex.Message, "NOT_FOUND"),

            NotSupportedException =>
                (HttpStatusCode.NotImplemented, ex.Message, "NOT_SUPPORTED"),

            UnauthorizedAccessException =>
                (HttpStatusCode.Unauthorized, "无访问权限", "UNAUTHORIZED"),

            _ => (HttpStatusCode.InternalServerError, "服务器内部错误，请联系管理员", "INTERNAL_ERROR")
        };

        // 服务器错误需要记录完整堆栈（业务错误只记录警告）
        if (statusCode == HttpStatusCode.InternalServerError)
            _logger.LogError(ex, "未处理的服务器异常: {Path}", context.Request.Path);
        else
            _logger.LogWarning("业务异常 [{Code}] {Path}: {Message}",
                (int)statusCode, context.Request.Path, ex.Message);

        context.Response.StatusCode  = (int)statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";

        var response = ApiResponse.Fail(message);
        response.ErrorCode = code;
        response.TraceId = context.TraceIdentifier;
        if (ex is ControlValueMismatchException mismatch)
            response.ErrorDetails = new
            {
                outcome = "Mismatch",
                targetRawValue = mismatch.TargetRawValue,
                actualRawValue = mismatch.ActualRawValue,
                actualEngineeringValue = mismatch.ActualEngineeringValue,
                unit = mismatch.Unit,
                readBackAt = mismatch.ReadBackAt
            };
        var json     = JsonSerializer.Serialize(response, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });

        await context.Response.WriteAsync(json);
    }
}
