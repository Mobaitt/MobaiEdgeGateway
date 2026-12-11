// 业务说明：本 Web API 模块处理点位模板的定义、应用与维护的 HTTP 边界，校验请求和访问权限后调用应用业务并返回稳定契约。
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Modbus;
using System.ComponentModel.DataAnnotations;

namespace EdgeGateway.WebApi.Contracts.DataPoints;
/// <summary>
/// 定义点位模板的定义、应用与维护操作的请求数据契约，承载业务所需输入并作为接口校验边界。
/// </summary>

public class CreateDataPointTemplateRequest
{
    [Required, MaxLength(100)]
    public string Name { get; set; } = string.Empty;

    [MaxLength(500)]
    public string? Description { get; set; }
}
/// <summary>
/// 定义点位模板的定义、应用与维护操作的请求数据契约，承载业务所需输入并作为接口校验边界。
/// </summary>

public class ApplyDataPointTemplateRequest
{
    public bool OverwriteExisting { get; set; }
}
/// <summary>
/// 定义点位模板的定义、应用与维护操作的请求数据契约，承载业务所需输入并作为接口校验边界。
/// </summary>

public class DataPointTemplatePointRequest
{
    [Required, MaxLength(100)]
    public string Name { get; set; } = string.Empty;
    [Required, MaxLength(200)]
    public string TagSuffix { get; set; } = string.Empty;
    public string? Description { get; set; }
    [Required, MaxLength(200)]
    public string Address { get; set; } = string.Empty;
    public DataValueType DataType { get; set; }
    public double Scale { get; set; } = 1;
    public double Offset { get; set; }
    public string? Unit { get; set; }
    public byte? ModbusSlaveId { get; set; }
    public ModbusByteOrder? ModbusByteOrder { get; set; }
    public byte RegisterLength { get; set; } = 1;
    public bool IsEnabled { get; set; } = true;
    public bool IsControllable { get; set; }
}
/// <summary>
/// 定义点位模板的定义、应用与维护操作的请求数据契约，承载业务所需输入并作为接口校验边界。
/// </summary>

public class UpdateDataPointTemplateRequest
{
    [Required, MaxLength(100)]
    public string Name { get; set; } = string.Empty;
    [MaxLength(500)]
    public string? Description { get; set; }
    public List<DataPointTemplatePointRequest> Points { get; set; } = new();
}
