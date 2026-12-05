using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Modbus;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace EdgeGateway.WebApi.Contracts.DataPoints;

public class PagedRequest
{
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 20;
}

public class ControlDataPointRequest
{
    [Required(ErrorMessage = "Tag is required")]
    [MaxLength(200)]
    public string Tag { get; set; } = string.Empty;

    [Required(ErrorMessage = "Target value is required")]
    public JsonElement Value { get; set; }
}

public class QueryDataPointsRequest : PagedRequest
{
    public string? Search { get; set; }
    public DataValueType? DataType { get; set; }
    public bool? IsEnabled { get; set; }
}

public class QueryChannelMappingsRequest : PagedRequest
{
    public string? Search { get; set; }
    public bool? IsEnabled { get; set; }
}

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

public class ImportDataPointsRequest
{
    [MinLength(1, ErrorMessage = "导入文件中没有点位")]
    [MaxLength(2000, ErrorMessage = "单次最多导入 2000 个点位")]
    public List<CreateDataPointRequest> Items { get; set; } = [];
}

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
