// 业务说明：本 Web API 模块处理点位配置、实时值、诊断与控制的 HTTP 边界，校验请求和访问权限后调用应用业务并返回稳定契约。
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Modbus;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;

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

    /// <summary>控制目标语义；省略时保持旧客户端的 Raw 原始协议值语义。</summary>
    public EdgeGateway.Application.DataPoints.ControlValueMode? ValueMode { get; set; }

    /// <summary>客户端给本次命令设定的 UTC 截止时间；重放沿用首次登记的截止时间。</summary>
    public DateTimeOffset? ExpiresAt { get; set; }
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

    /// <summary>管理员明确确认的控制业务范围策略。</summary>
    public bool ControlPolicyConfirmed { get; set; }
    [MaxLength(64)] public string? ControlMin { get; set; }
    [MaxLength(64)] public string? ControlMax { get; set; }
    [MaxLength(64)] public string? ControlTolerance { get; set; }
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
    private string? _controlMin;
    private string? _controlMax;
    private string? _controlTolerance;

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

    /// <summary>更新控制范围时可显式置空；策略确认状态与范围共同提交。</summary>
    public bool? ControlPolicyConfirmed { get; set; }
    /// <summary>Setter 记录字段是否提交，使显式 null 与字段缺失保持不同更新语义。</summary>
    [JsonIgnore] public bool HasControlMin { get; private set; }
    [JsonIgnore] public bool HasControlMax { get; private set; }
    [JsonIgnore] public bool HasControlTolerance { get; private set; }
    [MaxLength(64), JsonPropertyName("controlMin")]
    public string? ControlMin { get => _controlMin; set { HasControlMin = true; _controlMin = value; } }
    [MaxLength(64), JsonPropertyName("controlMax")]
    public string? ControlMax { get => _controlMax; set { HasControlMax = true; _controlMax = value; } }
    [MaxLength(64), JsonPropertyName("controlTolerance")]
    public string? ControlTolerance { get => _controlTolerance; set { HasControlTolerance = true; _controlTolerance = value; } }
}
