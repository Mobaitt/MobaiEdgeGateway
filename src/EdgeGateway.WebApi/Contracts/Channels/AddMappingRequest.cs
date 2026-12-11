// 业务说明：本 Web API 模块处理发送通道与点位之间的映射关系的 HTTP 边界，校验请求和访问权限后调用应用业务并返回稳定契约。
using System.ComponentModel.DataAnnotations;

namespace EdgeGateway.WebApi.Contracts.Channels;

/// <summary>添加单条数据点映射请求</summary>
public class AddMappingRequest
{
    /// <summary>目标数据点 ID</summary>
    [Required(ErrorMessage = "数据点 ID 不能为空")]
    public int DataPointId { get; set; }
}
