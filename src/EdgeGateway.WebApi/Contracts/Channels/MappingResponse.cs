// 业务说明：本 Web API 模块处理发送通道与点位之间的映射关系的 HTTP 边界，校验请求和访问权限后调用应用业务并返回稳定契约。
namespace EdgeGateway.WebApi.Contracts.Channels;

/// <summary>通道 - 数据点映射关系详情响应</summary>
public class MappingResponse
{
    public int Id { get; set; }
    public int ChannelId { get; set; }
    public string ChannelName { get; set; } = string.Empty;
    public int? DataPointId { get; set; }

    /// <summary>数据点 Tag（如 "Device01.Temperature"）</summary>
    public string DataPointTag { get; set; } = string.Empty;

    public string DataPointName { get; set; } = string.Empty;

    public bool IsEnabled { get; set; }
    public DateTime CreatedAt { get; set; }

}
