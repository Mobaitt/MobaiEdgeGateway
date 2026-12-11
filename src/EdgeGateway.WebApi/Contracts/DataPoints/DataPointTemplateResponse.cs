// 业务说明：本 Web API 模块处理点位模板的定义、应用与维护的 HTTP 边界，校验请求和访问权限后调用应用业务并返回稳定契约。
using EdgeGateway.Domain.DataPoints;

namespace EdgeGateway.WebApi.Contracts.DataPoints;
/// <summary>
/// 定义点位模板的定义、应用与维护操作的响应数据契约，向调用方呈现稳定且与内部实体解耦的结果。
/// </summary>

public class DataPointTemplateResponse
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string Protocol { get; set; } = string.Empty;
    public int PointCount { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    /// <summary>
    /// 将点位模板领域对象映射为管理 API 返回模型。
    /// </summary>
    public static DataPointTemplateResponse FromEntity(DataPointTemplate template)
    {
        var pointCount = 0;
        try
        {
            pointCount = System.Text.Json.JsonSerializer.Deserialize<List<DataPointTemplateItem>>(template.PointsJson)?.Count ?? 0;
        }
        catch (System.Text.Json.JsonException)
        {
            // 坏模板内容由套用接口报告，列表接口仍可正常展示模板名称。
        }

        return new DataPointTemplateResponse
        {
            Id = template.Id,
            Name = template.Name,
            Description = template.Description,
            Protocol = template.Protocol.ToString(),
            PointCount = pointCount,
            CreatedAt = template.CreatedAt,
            UpdatedAt = template.UpdatedAt
        };
    }
}
/// <summary>
/// 定义点位模板的定义、应用与维护操作的响应数据契约，向调用方呈现稳定且与内部实体解耦的结果。
/// </summary>

public class DataPointTemplateDetailResponse : DataPointTemplateResponse
{
    public List<DataPointTemplateItem> Points { get; set; } = new();

    private static readonly System.Text.Json.JsonSerializerOptions JsonOptions =
        new(System.Text.Json.JsonSerializerDefaults.Web);

    /// <summary>
    /// 将模板和点位明细映射为完整的管理 API 返回模型。
    /// </summary>
    public static DataPointTemplateDetailResponse FromEntityWithPoints(DataPointTemplate template)
    {
        var result = new DataPointTemplateDetailResponse
        {
            Id = template.Id,
            Name = template.Name,
            Description = template.Description,
            Protocol = template.Protocol.ToString(),
            CreatedAt = template.CreatedAt,
            UpdatedAt = template.UpdatedAt
        };

        try
        {
            result.Points = System.Text.Json.JsonSerializer.Deserialize<List<DataPointTemplateItem>>(template.PointsJson, JsonOptions) ?? new();
        }
        catch (System.Text.Json.JsonException)
        {
            result.Points = new();
        }

        result.PointCount = result.Points.Count;
        return result;
    }
}
