// 业务说明：本 Web API 模块处理管理端身份认证、权限校验与凭据保护的 HTTP 边界，校验请求和访问权限后调用应用业务并返回稳定契约。
namespace EdgeGateway.WebApi.Security;
/// <summary>
/// 声明管理端身份认证、权限校验与凭据保护运行所需的配置项，并集中表达默认值及其业务用途。
/// </summary>

public sealed class GatewayAuthenticationOptions
{
    /// <summary>允许登录管理端的用户列表，账号口令应由 User Secrets 或受控环境配置注入。</summary>
    public List<GatewayUserOptions> Users { get; set; } = [];
    /// <summary>HTTP 主动上报使用的 API Key；只授予上报权限，不复用管理员密码。</summary>
    public string? HttpIngressApiKey { get; set; }
    /// <summary>HTTP 上报密钥轮换窗口允许的新旧密钥集合；轮换完成后移除旧密钥。</summary>
    public List<string> HttpIngressApiKeys { get; set; } = [];
}
/// <summary>
/// 声明管理端身份认证、权限校验与凭据保护运行所需的配置项，并集中表达默认值及其业务用途。
/// </summary>

public sealed class GatewayUserOptions
{
    /// <summary>用于管理端登录和审计记录的账号名。</summary>
    public string Username { get; set; } = string.Empty;
    /// <summary>配置源提供的输入口令；认证服务加载后进行安全哈希处理，禁止写入日志。</summary>
    public string Password { get; set; } = string.Empty;
    /// <summary>该账号可执行的业务权限集合，例如只读、设备控制或系统管理。</summary>
    public List<string> Permissions { get; set; } = [];
}
/// <summary>
/// 描述认证通过的网关用户及其可执行的管理权限。
/// </summary>

public sealed record AuthenticatedGatewayUser(string Username, IReadOnlyList<string> Permissions);
