// 业务说明：仅允许网关自动化测试访问升级代理内部校验入口，验证安全边界而不启动真实部署命令。
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("EdgeGateway.Tests")]
