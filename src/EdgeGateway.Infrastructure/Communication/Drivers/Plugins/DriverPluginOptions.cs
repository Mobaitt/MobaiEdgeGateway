// 业务说明：本通信适配模块负责驱动插件的发现、隔离加载与运行的协议交互，把设备或目标端的数据格式转换为网关统一契约。
namespace EdgeGateway.Infrastructure.Communication.Drivers.Plugins;

/// <summary>声明驱动插件是否启用、程序集目录和可信摘要白名单；摘要用于校验内容完整性，不替代发布者认证。</summary>
public sealed class DriverPluginOptions
{
    /// <summary>是否扫描并加载外部驱动插件；默认关闭，避免未审核代码进入网关进程。</summary>
    public bool Enabled { get; set; }

    /// <summary>插件包存放目录，相对路径以网关工作目录为基准。</summary>
    public string Directory { get; set; } = "plugins";

    /// <summary>可信插件目录的 SHA-256 摘要白名单，应由受控配置源维护而不是随插件包提供。</summary>
    public string[] TrustedSha256 { get; set; } = [];
}
