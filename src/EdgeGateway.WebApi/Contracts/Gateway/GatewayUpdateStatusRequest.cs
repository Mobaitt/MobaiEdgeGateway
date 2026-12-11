// 业务说明：本 Web API 模块处理网关版本发布、签名校验与远程升级的 HTTP 边界，校验请求和访问权限后调用应用业务并返回稳定契约。
using System.ComponentModel.DataAnnotations;

namespace EdgeGateway.WebApi.Contracts.Gateway;
/// <summary>
/// 定义网关版本发布、签名校验与远程升级操作的请求数据契约，承载业务所需输入并作为接口校验边界。
/// </summary>

public sealed class GatewayUpdateStatusRequest
{
    [Required, StringLength(32)]
    [RegularExpression("^(Downloading|Verifying|Applying|Applied|RolledBack|Failed)$")]
    public string Status { get; set; } = string.Empty;

    [StringLength(500)]
    public string? Message { get; set; }
}
