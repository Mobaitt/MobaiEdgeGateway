// 业务说明：本 Web API 模块处理设备配置、运行状态与生命周期的 HTTP 边界，校验请求和访问权限后调用应用业务并返回稳定契约。
using EdgeGateway.Domain.Devices;
using System.ComponentModel.DataAnnotations;

namespace EdgeGateway.WebApi.Contracts.Devices;

/// <summary>
/// 创建设备请求。
/// </summary>
public class CreateDeviceRequest
{
    [Required(ErrorMessage = "设备名称不能为空")]
    [MaxLength(100)]
    public string Name { get; set; } = string.Empty;

    [Required(ErrorMessage = "设备编码不能为空")]
    [MaxLength(50)]
    public string Code { get; set; } = string.Empty;

    public string? Description { get; set; }

    [Required(ErrorMessage = "通信协议不能为空")]
    [EnumDataType(typeof(CollectionProtocol), ErrorMessage = "不支持的通信协议")]
    public CollectionProtocol Protocol { get; set; }

    /// <summary>Optional existing physical connection to share explicitly.</summary>
    public int? ConnectionId { get; set; }

    [Required(ErrorMessage = "设备地址不能为空")]
    [MaxLength(200)]
    public string Address { get; set; } = string.Empty;

    public int? Port { get; set; }

    /// <summary>JSON settings for the selected southbound driver; secret values are optional on update.</summary>
    [MaxLength(10000)]
    public string DriverConfigurationJson { get; set; } = "{}";

    [Range(0, 1, ErrorMessage = "Modbus 通信方式无效")]
    public int ModbusMode { get; set; }

    [Range(50, 1000000, ErrorMessage = "波特率范围：50 - 1000000")]
    public int ModbusBaudRate { get; set; } = 9600;

    [Range(8, 8, ErrorMessage = "Modbus RTU 数据位固定为 8 位")]
    public int ModbusDataBits { get; set; } = 8;

    [Range(0, 2, ErrorMessage = "校验位无效")]
    public int ModbusParity { get; set; }

    [Range(1, 2, ErrorMessage = "停止位无效")]
    public int ModbusStopBits { get; set; } = 1;

    [Range(100, 60000, ErrorMessage = "采集周期范围：100ms - 60000ms")]
    public int PollingIntervalMs { get; set; } = 1000;

    public bool IsEnabled { get; set; } = true;
    public bool ReconnectEnabled { get; set; } = true;

    [Range(1, 100, ErrorMessage = "单轮重连次数范围：1 - 100")]
    public int ReconnectRetryCount { get; set; } = 3;

    [Range(100, 60000, ErrorMessage = "单次重连间隔范围：100ms - 60000ms")]
    public int ReconnectRetryDelayMs { get; set; } = 1000;

    [Range(500, 600000, ErrorMessage = "轮次重连间隔范围：500ms - 600000ms")]
    public int ReconnectIntervalMs { get; set; } = 5000;

    [Range(1, 100, ErrorMessage = "连续读取失败阈值范围：1 - 100")]
    public int MaxConsecutiveReadFailures { get; set; } = 3;

    [Range(3, 1000, ErrorMessage = "失败比例统计窗口范围：3 - 1000")]
    public int ReadFailureWindowSize { get; set; } = 10;

    [Range(1, 100, ErrorMessage = "读取失败比例阈值范围：1 - 100")]
    public double ReadFailureRateThresholdPercent { get; set; } = 50;
}
