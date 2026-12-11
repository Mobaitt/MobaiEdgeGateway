// 业务说明：本 Web API 模块处理点位配置、实时值、诊断与控制的 HTTP 边界，校验请求和访问权限后调用应用业务并返回稳定契约。
using System.ComponentModel.DataAnnotations;

namespace EdgeGateway.WebApi.Contracts.DataPoints;

/// <summary>批量绑定数据点到通道请求</summary>
public class BindDataPointsRequest
{
    /// <summary>要绑定到该通道的数据点ID列表（至少一个）</summary>
    [Required]
    [MinLength(1, ErrorMessage = "至少选择一个数据点")]
    public List<int> DataPointIds { get; set; } = new();
}
