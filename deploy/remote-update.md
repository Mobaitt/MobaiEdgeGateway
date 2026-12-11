# 网关主机更新代理

`EdgeGateway.Updater` 是运行在网关主机上的独立进程。它以 HTTPS 轮询协调端，验证逐网关 RSA-PSS/SHA-256 签名清单、目标网关、签名 Key ID、摘要固定镜像和 registry allow-list，再通过现有部署脚本切换容器。更新代理不运行在网关容器中，也不需要把 Docker socket 挂进应用容器。

## 配置

复制 `gateway-updater.config.example.json` 并填入：

- `coordinatorUrl`：协调端的 `/api/gateway-management/updates` 地址；生产环境必须 HTTPS。
- `gatewayId` 与 `agentToken`：该网关已登记的 ID 和专用 Bearer Token。
- `signingKeys`：协调端签名密钥对应的 Key ID 到公钥 PEM 路径的映射，可同时保留新旧密钥完成轮换。
- `allowedRegistries`：允许拉取镜像的 registry 主机名，可含端口；不能写仓库路径或通配符。
- `deploymentScriptPath`：本机部署脚本的完整路径。

部署脚本使用固定的数据卷和端口映射。需要传入应用配置时，将 `gateway.env` 放在部署脚本目录的 `deploy/gateway.env`，或设置 `EDGE_GATEWAY_ENV_FILE` 指向受保护的文件；新容器创建和远程更新都会加载它。不要把应用密钥写进镜像。

协调端私钥只配置在 `GatewayManagement:ReleaseSigningPrivateKeyPem` secret 中。私钥绝不能复制到网关主机。保护 updater 配置文件，里面含有网关 API Token；Linux 建议仅服务账户可读（`chmod 600`），Windows 通过 ACL 限定为 SYSTEM 和管理员。

公钥生成示例：

```bash
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:3072 -out release-private.pem
openssl pkey -in release-private.pem -pubout -out release-public.pem
```

将公钥配置到目标网关主机；将私钥 PEM 写入协调端 secret store。协调端的 `ReleaseSigningKeyId` 必须存在于主机 `signingKeys` 映射中。轮换时先添加新公钥，切换中心端后再等旧发布完成并删除旧公钥。

## Linux 安装

先发布 updater，并把输出目录中的文件、公钥和 `deploy.sh` 放到配置中的路径。可在开发机从仓库根目录执行：

```bash
dotnet publish src/EdgeGateway.Updater/EdgeGateway.Updater.csproj --configuration Release --output ./updater-publish
```

将发布目录复制到网关主机，安装 .NET 10 Runtime、Docker Engine，然后建立专用用户并授予 Docker socket 访问权（`docker` 组权限等同主机管理员权限）：

```bash
sudo useradd --system --home /opt/mobai-edge-gateway-updater --shell /usr/sbin/nologin mobai-gateway-updater
sudo install -d -o root -g mobai-gateway-updater -m 0750 /etc/mobai-edge-gateway
sudo install -o root -g mobai-gateway-updater -m 0640 updater.json /etc/mobai-edge-gateway/updater.json
sudo install -m 0644 gateway-updater.service /etc/systemd/system/gateway-updater.service
sudo systemctl daemon-reload
sudo systemctl enable --now gateway-updater.service
```

服务单元示例假定 updater 安装在 `/opt/mobai-edge-gateway-updater`。updater 可从 JSON 配置读取设置；相同名称的 `GatewayUpdater__...` 环境变量优先级更高。部署脚本与公钥路径需按 `updater.json` 设置。

## Windows 安装

安装 .NET 10 Runtime 和 Docker Engine。在开发机发布 updater 并将输出复制到 `C:\MobaiEdgeGatewayUpdater`；将 `deploy.ps1`、`run-gateway-updater.ps1` 和配置文件放到各自路径。用管理员 PowerShell 执行：

```powershell
./deploy/install-gateway-updater.ps1 `
  -UpdaterDllPath 'C:\MobaiEdgeGatewayUpdater\EdgeGateway.Updater.dll' `
  -ConfigPath 'C:\ProgramData\MobaiEdgeGateway\updater.json'
```

计划任务以 SYSTEM 身份启动代理；部署前确认该身份能访问 Docker Engine 和私有 Registry 登录凭据。日志写入配置文件同目录的 `updater.log`，同时可检查计划任务运行状态及“上次运行结果”。

Windows 配置中的 `signingKeys` 公钥路径和 `deploymentScriptPath` 必须换成 Windows 绝对路径，例如 `C:\ProgramData\MobaiEdgeGateway\release-public.pem` 和 `C:\MobaiEdgeGateway\deploy.ps1`。

## 发布及回滚

协调端发布的镜像必须固定完整 `sha256` digest。主机代理会检查签名、目标网关、Key ID、允许的 registry 和拉取后的镜像 digest。更新沿用 `deploy.sh --image <image@sha256:...>` 或 `deploy.ps1 -Image <image@sha256:...>` 完成健康探测；失败时部署脚本自动恢复上一容器并报告 `RolledBack`。协调端看板会显示 Pending、Downloading、Verifying、Applying、Applied、RolledBack 或 Failed。

更新代理当前以容器级 `/health/ready` 作为成功条件，回滚复用已有数据卷备份与上一容器。它不接受任意命令或脚本作为发布内容。身份凭据轮换需同步更新协调端 Token 与主机配置；签名密钥轮换需在主机预先部署新公钥及 Key ID 后再发新签名发布。
