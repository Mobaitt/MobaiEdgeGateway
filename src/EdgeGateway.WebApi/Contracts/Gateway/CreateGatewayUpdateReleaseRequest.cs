// 业务说明：本 Web API 模块处理网关版本发布、签名校验与远程升级的 HTTP 边界，校验请求和访问权限后调用应用业务并返回稳定契约。
using System.ComponentModel.DataAnnotations;

namespace EdgeGateway.WebApi.Contracts.Gateway;
/// <summary>
/// 定义网关版本发布、签名校验与远程升级操作的请求数据契约，承载业务所需输入并作为接口校验边界。
/// </summary>

public sealed class CreateGatewayUpdateReleaseRequest
{
    [Required, StringLength(64, MinimumLength = 1)]
    [RegularExpression("^[A-Za-z0-9][A-Za-z0-9.+_-]{0,63}$")]
    public string Version { get; set; } = string.Empty;

    [Required, StringLength(512, MinimumLength = 1)]
    [RegularExpression("^[a-z0-9][a-z0-9.:/_-]*@sha256:[a-f0-9]{64}$")]
    public string ImageReference { get; set; } = string.Empty;

    [StringLength(1000)]
    public string? ReleaseNotes { get; set; }

    [Required, MinLength(1), MaxLength(100)]
    public List<string> GatewayIds { get; set; } = [];
}
