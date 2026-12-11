# 网关远程更新

中心端可为登记网关创建不可变 Docker 镜像发布并签名。发布只包含镜像 digest 和元数据，不包含脚本、shell 命令或可变标签。

## 签名密钥

使用 RSA 3072 位或更强密钥。私钥只配置在中心端的受保护密钥存储中，不能提交到代码仓库：

```powershell
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:3072 -out gateway-update-private.pem
openssl pkey -in gateway-update-private.pem -pubout -out gateway-update-public.pem
$env:GatewayManagement__ReleaseSigningPrivateKeyPem = Get-Content -Raw .\gateway-update-private.pem
$env:GatewayManagement__ReleaseSigningKeyId = 'primary'
```

主机侧更新代理通过 `signingKeys` 映射固定信任一个或多个公钥及其 Key ID。发布前，中心端必须已配置目标网关的专用 Agent Token。轮换密钥时先向各 updater 主机添加新公钥，再由中心端切换私钥和 Key ID；旧公钥要保留到旧任务结束。

## 发布与领取 API

- `POST /api/gateway-management/updates/releases`：`system:admin` 创建发布并选择目标网关。imageReference 必须形如 registry.example.com/mobai/edge@sha256:<64位小写十六进制摘要>。
- `GET /api/gateway-management/updates`：`system:admin` 查看各网关当前更新状态。
- `GET /api/gateway-management/updates/{gatewayId}`：网关使用专属 Bearer Token 领取当前任务。
- `POST /api/gateway-management/updates/{gatewayId}/{releaseId}/status`：网关上报状态。

每台网关收到单独签名的 JSON payload，字段固定为 schemaVersion、keyId、gatewayId、releaseId、version、imageReference、digest、issuedAtUtc、releaseNotes。API 返回原始 payload 的 Base64 和 RSA-PSS/SHA-256 签名。代理必须先验证签名，再验证目标 gateway ID、digest 与镜像来源 allow-list，之后才可拉取镜像。

状态顺序为 Pending → Downloading → Verifying → Applying → Applied；失败可以在中间状态报告 Failed，安装后回退则报告 RolledBack。终态任务不会再次下发；管理员重新分配新 release 才会重试。

## 主机代理

`src/EdgeGateway.Updater` 是独立运行在 Docker 主机上的 .NET 10 进程。它校验清单签名、目标网关、Key ID、镜像 digest 和允许的 registry，拉取镜像后调用部署脚本切换容器；失败时读取部署脚本的自动回滚结果并上报状态。不要把 Docker socket 挂进网关应用容器。

部署说明、Linux systemd 单元和 Windows 启动计划任务脚本见 [主机更新代理安装说明](../deploy/remote-update.md)。主机配置文件需包含协调端地址、网关 Token、公钥路径、允许的 registry 和部署脚本路径。私钥只保留在中心端。

更新代理对正在执行的任务会在进程重启后继续处理，部署脚本检测到目标 digest 已健康运行时会按成功返回，避免重复切换。
