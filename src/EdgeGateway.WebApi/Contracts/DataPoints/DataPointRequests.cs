// 业务说明：本 Web API 模块处理点位配置、实时值、诊断与控制的 HTTP 边界，校验请求和访问权限后调用应用业务并返回稳定契约。
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Modbus;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace EdgeGateway.WebApi.Contracts.DataPoints;
/// <summary>
/// 定义点位配置、实时值、诊断与控制操作的请求数据契约，承载业务所需输入并作为接口校验边界。
/// </summary>

public class PagedRequest
{
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 20;
}
/// <summary>
/// 定义点位配置、实时值、诊断与控制操作的请求数据契约，承载业务所需输入并作为接口校验边界。
/// </summary>

public class ControlDataPointRequest
{
    /// <summary>客户端稳定命令编号，网络重试时复用同一编号以避免重复写入设备。</summary>
    [MaxLength(64)]
    [RegularExpression("^[A-Za-z0-9._:-]+$")]
    public string? CommandId { get; set; }

    [Required(ErrorMessage = "Tag is required")]
    [MaxLength(200)]
    public string Tag { get; set; } = string.Empty;

    [Required(ErrorMessage = "Target value is required")]
    public JsonElement Value { get; set; }
}
/// <summary>
/// 定义点位配置、实时值、诊断与控制操作的请求数据契约，承载业务所需输入并作为接口校验边界。
/// </summary>

public class QueryDataPointsRequest : PagedRequest
{
    public string? Search { get; set; }
    public DataValueType? DataType { get; set; }
    public bool? IsEnabled { get; set; }
}
/// <summary>
/// 定义点位配置、实时值、诊断与控制操作的请求数据契约，承载业务所需输入并作为接口校验边界。
/// </summary>

public class QueryChannelMappingsRequest : PagedRequest
{
    public string? Search { get; set; }
    public bool? IsEnabled { get; set; }
}
/// <summary>
/// 定义点位配置、实时值、诊断与控制操作的请求数据契约，承载业务所需输入并作为接口校验边界。
/// </summary>

public class CreateDataPointRequest
{
    public double Scale { get; set; } = 1;
    public double Offset { get; set; }

    [Required(ErrorMessage = "Name is required")]
    [MaxLength(100)]
    public string Name { get; set; } = string.Empty;

    [Required(ErrorMessage = "Tag is required")]
    [MaxLength(200)]
    public string Tag { get; set; } = string.Empty;

    public string? Description { get; set; }

    [Required(ErrorMessage = "Address is required")]
    [MaxLength(200)]
    public string Address { get; set; } = string.Empty;

    [Required(ErrorMessage = "Data type is required")]
    public DataValueType DataType { get; set; }

    [MaxLength(20)]
    public string? Unit { get; set; }

    public byte? ModbusSlaveId { get; set; } = 1;
    public ModbusByteOrder? ModbusByteOrder { get; set; }
    public byte RegisterLength { get; set; } = 1;
    public bool IsEnabled { get; set; } = true;
    public bool IsControllable { get; set; }
}
/// <summary>
/// 定义点位配置、实时值、诊断与控制操作的请求数据契约，承载业务所需输入并作为接口校验边界。
/// </summary>

public class ImportDataPointsRequest
{
    [MinLength(1, ErrorMessage = "导入文件中没有点位")]
    [MaxLength(2000, ErrorMessage = "单次最多导入 2000 个点位")]
    public List<CreateDataPointRequest> Items { get; set; } = [];
}
/// <summary>
/// 定义点位配置、实时值、诊断与控制操作的请求数据契约，承载业务所需输入并作为接口校验边界。
/// </summary>

public class UpdateDataPointRequest
{
    public double? Scale { get; set; }
    public double? Offset { get; set; }

    [MaxLength(100)]
    public string? Name { get; set; }

    public string? Description { get; set; }

    [MaxLength(200)]
    public string? Tag { get; set; }

    [MaxLength(200)]
    public string? Address { get; set; }

    public DataValueType? DataType { get; set; }

    [MaxLength(20)]
    public string? Unit { get; set; }

    public byte? ModbusSlaveId { get; set; }
    public ModbusByteOrder? ModbusByteOrder { get; set; }
    public byte? RegisterLength { get; set; }
    public bool? IsEnabled { get; set; }
    public bool? IsControllable { get; set; }
}
