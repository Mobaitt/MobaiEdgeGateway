# 网关认证与权限配置

Web API 使用 ASP.NET Core Cookie Authentication。没有登录 Cookie 的 API 请求默认返回 `401`；权限不足返回 `403`。登录 Cookie 为 HttpOnly、SameSite Strict，生产环境仅通过 HTTPS 设置。登录接口每个来源 IP 每分钟最多允许 5 次尝试，写请求还需带防伪令牌。

## 配置管理账号

账号与权限由环境变量或 .NET User Secrets 管理，修改配置后需重启网关；不要把密码放进已提交的 `appsettings.json`。开发环境可在 `src/EdgeGateway.WebApi` 目录配置 User Secrets，例如：

```powershell
dotnet user-secrets init
dotnet user-secrets set "Authentication:Users:0:Username" "admin"
dotnet user-secrets set "Authentication:Users:0:Password" "替换为随机生成的长密码"
dotnet user-secrets set "Authentication:Users:0:Permissions:0" "system:admin"
```

环境变量对应名称为 `Authentication__Users__0__Username`、`Authentication__Users__0__Password` 和 `Authentication__Users__0__Permissions__0`。密码至少 14 个字符。可为额外账号配置索引 `1`、`2` 等，并只授予所需权限。配置中的密码由 ASP.NET Core `PasswordHasher` 在进程启动时加盐哈希后校验；程序不会将密码或登录凭据写入日志或数据库。

可配置权限：

| 权限 | 用途 |
| --- | --- |
| `device:read` | 查看设备、驱动、枚举和网关状态 |
| `device:manage` | 创建设备、修改设备、删除设备及启停采集 |
| `datapoint:read` | 查看及诊断点位 |
| `datapoint:manage` | 创建、编辑、删除、导入点位及应用模板 |
| `datapoint:write` | 写入允许控制的点位 |
| `channel:manage` | 查看和管理发送通道及映射 |
| `rule:manage` | 查看和管理规则 |
| `system:admin` | 完整管理权限 |

`device:manage`、`datapoint:manage` 等管理权限不会自动包含读取权限；页面需要查看对应资源时，请同时授予相应的 `*:read` 权限。点位写入仍受点位启用状态、`IsControllable` 和协议写入/回读校验限制。

## HTTP 主动上报

`/api/http-data/*` 默认校验独立的 `X-API-Key` 请求头。设置环境变量 `Authentication__HttpIngressApiKey`，值至少 32 个 UTF-8 字节，并通过部署环境的密钥管理功能分发给访问客户端。密钥轮换期间可配置 `Authentication__HttpIngressApiKeys__0`、`__1` 等新旧密钥，客户端切换完成后移除旧密钥。未配置密钥时，需要校验的端点会拒绝请求。

HTTP 通道在「提供数据接口」模式下可以将「访问校验」设为「不校验」。保存后，能够访问该通道地址的客户端可直接发起 `GET` 读取数据。其他通道各自使用自己的访问校验设置，入口按来源 IP 进行全局速率限制。

## 网络与开发环境

生产环境应在 HTTPS 反向代理后运行，使登录 Cookie 的 Secure 标记生效；不要把控制 API 直接暴露到公网。若前端与 API 分离部署，在 `Cors:AllowedOrigins` 中配置完整、精确的前端源（例如 `https://gateway.example.internal`），不得使用通配符。开发环境的 Vite 来源已限定为 `localhost:3000` 和 `127.0.0.1:3000`。

首次部署没有配置用户时，所有管理 API 都保持未授权状态；先通过环境变量或 User Secrets 设置账号，再启动前端登录。
