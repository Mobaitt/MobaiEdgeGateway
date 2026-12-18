# Round8 最终修复与发布验收报告

## 验收结论

Round8 软件修复已落在 `codex/round8-release-validation` 工作分支，软件门禁已在本机 Windows 运行通过。尚不能给出完整 RC/生产验收结论：Linux runner 尚未执行，当前机器没有 Docker，72 小时稳定性及真实 PLC/RTU/RS485 现场验证也未执行。本报告不把这些项目记作通过。

本轮没有提交或推送。基线及当前 HEAD 为 `db8271654e7a3cd0de4008a541d8417931fca76d`；修改尚未生成最终 commit SHA。

基线环境：Windows 10.0.26300、.NET SDK 10.0.102（运行时 10.0.2）、Node.js 24.24.0、pnpm 11.25.0。仓库 `global.json` 固定 .NET SDK 10.0.102。前端以 `pnpm-lock.yaml` 为唯一锁文件，已删除重复的 `package-lock.json`，没有升级业务依赖。

## R8-01 至 R8-08 交付

| 项目 | 实施与证据 | 状态 |
|---|---|---|
| R8-01 构建和测试基础设施 | 修正重复测试属性；HTTP 测试以 `dotnet <程序集.dll>` 和参数数组启动 API，从进程启动起并行有界采集日志，独立目录/动态端口/真实健康检查/有界进程树清理；增加进程日志单测。CrashHarness 已纳入解决方案构建图。Windows 全量构建和测试通过。 | 软件修复完成；Linux 干净 runner 待 CI 执行 |
| R8-02 控制目标与授权迁移 | 按用户此前明确的产品决定，不恢复“确认控制/撤销授权”流程，保留“允许控制”开关作为显式控制许可。点位物理目标或策略变化、设备连接变化、设备停用会撤销许可并递增策略版本；重新启用不会恢复许可；CSV/模板不授予许可。旧库通过一次性迁移把既有 `IsControllable=true` 重置为 false。相关回归通过。 | 按用户选择的等效安全策略完成 |
| R8-03 回读与采集缓存 | 控制后只接受写入完成后主动读取的唯一样本；核对设备/点位/Tag、连接健康、Good 质量、原始值类型及时效边界。不可信回读返回未确认，不覆盖先前 Good 缓存。采集结果按真实身份校验，未知/错配/重复样本不能按数组位置重新绑定。 | 软件修复完成；现场驱动仍需授权联调 |
| R8-04 控制契约、审计和精度 | 保留命令登记先于写入、按 CommandId 幂等重放、Writing/Unknown 审计及 64 位整数文本处理；补强回读身份与可信度检查、配置二次核对及前端迟到响应隔离。数值边界矩阵见 T12–T17，尚未覆盖文档要求的每个排列组合。 | 核心实现完成；全矩阵部分验证 |
| R8-05 通道恢复状态机 | 配置和操作同事务写入；操作代际单调递增；新代际覆盖旧待处理操作；状态条件迁移不可回退；自动重试有指数退避/抖动/上限；手动重试重新核对最新目标；删除先落墓碑、释放运行时后清理可靠队列。增加 A/B 代际、到期重试和终态保护回归。 | 软件修复完成；完整故障注入部分验证 |
| R8-06 前端异步状态 | 202 显示为待应用；增加有 ChannelManage 权限的操作状态、最新代际查询和重试接口。刷新后恢复持久操作，显示 Worker/传输/入口状态；新操作取消旧轮询，页面卸载取消请求。控制命令状态按命令 ID 更新；退出/认证过期清除当前标签页索引但保留服务端审计。 | 软件修复完成；无浏览器端到端 runner，见 T23–T25 |
| R8-07 历史可靠性回归 | 执行原有 SQLite、Modbus、MQTT、WebSocket、HTTP、Worker、关闭及控制测试，并新增 Round8 回归。完整套件 262/262 通过。矩阵中需要 Linux、真实 Broker 或专门崩溃条件的项目仍按实际覆盖标注。 | 本机回归通过；专项场景部分待外部验证 |
| R8-08 CI、Docker 和发布门禁 | 新增 Windows/Linux Release workflow，统一 Node 22.16.0、pnpm 11.25.0、global.json SDK；产出 TRX/构建/前端日志。新增 Ubuntu Docker 无缓存构建、持久卷、健康检查、重启及优雅停止 smoke job；Dockerfile 前端 Node 镜像固定到 22.16.0。 | 工作流已写入；未推送触发；本机无 Docker |

## 主要修改文件

- 控制与采集：`DataPointControlService.cs`、`DataCollectionService.cs`、`CollectionResultIdentityValidator.cs`、`ControlConnectionFingerprint.cs`。
- 点位与迁移：`DeviceManagementService.cs`、`DataPointTemplateService.cs`、`DataPointRepository.cs`、`DatabaseInitializationExtensions.cs`。
- 通道操作：`ChannelConfigurationOperation.cs`、`ChannelOperationRevisionWriter.cs`、`ChannelRepository.cs`、`ChannelMappingRepository.cs`、`ChannelsController.cs`、`ChannelOperationStatus.cs`。
- 前端：`ChannelsView.vue`、`MappingsView.vue`、`DataPointsView.vue`、`useChannelOperationMonitor.ts`、`channelOperation.ts`、`controlCommand.ts`、`channel-operation-contract.test.mjs`。
- 发布验证：`.github/workflows/release-validation.yml`、`Dockerfile`、`src/EdgeGateway.Web/package.json`；移除 `src/EdgeGateway.Web/package-lock.json`。
- 回归测试：HTTP 子进程日志、控制回读身份/缓存、点位授权失效、模板/CSV、防止通道代际回退和迁移重复执行。

受保护的井场静态文件服务、路径映射和页面源文件没有纳入修改；最终 `git diff --name-only` 未包含这些路径。前端构建按仓库现有 Vite 配置输出到被忽略的 `wwwroot` 构建目录，不属于提交文件。

## 数据迁移与回滚

启动迁移在 `GatewayDataMigrations` 记录唯一 ID `20261218_ResetLegacyControlPermissions`。首次运行把旧点位 `IsControllable=1` 改为 0；点位、地址、历史审计及控制范围均保留。重复启动不会再次重置用户后来单独开启的许可。升级前必须使用 SQLite 一致性备份或停写后完整备份，不能只复制活跃 WAL 数据库主文件。

回滚时先停止服务，按备份流程恢复与旧二进制匹配的数据库，再部署对应旧版本。若恢复旧备份会还原旧许可位，只能在隔离和重新核对控制目标后使用；不要让旧程序直接打开不匹配的新数据库。当前没有对用户数据库做迁移或备份。

## 实际执行命令与日志

```powershell
& 'C:\Users\CQZT\.dotnet\dotnet.exe' restore EdgeGateway.sln
& 'C:\Users\CQZT\.dotnet\dotnet.exe' build EdgeGateway.sln -c Release --no-restore -p:UseSharedCompilation=false -m:1
& 'C:\Users\CQZT\.dotnet\dotnet.exe' test EdgeGateway.sln -c Release --no-build --logger 'trx;LogFileName=round8-tests-final.trx' --results-directory '.codex-test-output\round8'
pnpm --dir src/EdgeGateway.Web install --frozen-lockfile
pnpm --dir src/EdgeGateway.Web test
pnpm --dir src/EdgeGateway.Web run type-check
pnpm --dir src/EdgeGateway.Web run build
```

结果：.NET Release 构建 0 错误、22 条既有测试弃用/可空警告；.NET 测试 262 通过、0 失败、0 跳过；前端契约测试 10 通过、0 失败；类型检查和生产构建通过（有 Sass 旧 API 和 chunk 大小提示）。HTTP 子进程集成测试已在全量测试中实际通过。VSTest 在受限执行环境内不能连接 testhost；允许本机回环执行后全量测试通过。

日志和 TRX：`D:/Users/CQZT/RiderProjects/MobaiEdgeGateway/.codex-test-output/round8/`，包含 `dotnet-restore.log`、`dotnet-build-final.log`、`dotnet-test-final.log`、`round8-tests-final.trx`、`frontend-install.log`、`frontend-test.log`、`frontend-type-check.log` 和 `frontend-build.log`。该目录被忽略，不会进入提交。

## T01–T36 验收映射

| 编号 | 状态 | 本轮证据或未完成项 |
|---|---|---|
| T01 | 部分 | Windows SDK 10.0.102 restore/build/test 通过；Linux 干净 runner 要待推送后执行 workflow。 |
| T02 | 部分 | HTTP API 子进程实际启动、鉴权与清理测试通过；启动失败、超时、取消各自无残留进程的故障注入未全覆盖。 |
| T03 | 部分 | 旧结构迁移、控制许可重置、重复启动和数据保留测试通过；Round 6/7 脱敏生产数据库升级未实测。 |
| T04 | 部分 | 地址、连接目标变化会失效；站号、字节序、倍率、单位、范围未各自单独成例。 |
| T05 | 部分 | CSV、模板及设备启停许可不继承测试通过；复制功能专项及所有入口组合未实测。 |
| T06 | 部分 | 控制屏障、最新配置二次核对已存在；并发替换目标与物理写入的全排列压力测试未完成。 |
| T07 | 部分 | 管理/通道授权及控制权限基础测试通过；确认权限按用户决定不适用，历史审计跨用户查询隔离未覆盖全部角色组合。 |
| T08 | 通过 | 错设备/点位、重复、未知和错配样本测试；不可信回读不覆盖旧 Good 值。 |
| T09 | 部分 | Bad/空/异常回读路径已测；非有限值和每种空值组合未独立覆盖。 |
| T10 | 通过 | 可信 Good 回读确认及 mismatch 审计/重放测试通过。 |
| T11 | 部分 | 写后未知、超时和不自动重写路径存在；写入后取消、断连等排列未全部独立注入。 |
| T12 | 部分 | 原值/工程值规范化和偏移倍率核心测试通过；精确十进制边界矩阵未全覆盖。 |
| T13 | 部分 | Int64/UInt64 文本精度与相邻值测试通过；上下边界及各相邻组合未全部覆盖。 |
| T14 | 部分 | 整数类型校验、容差和范围验证已有测试；全部浮点量化边界未逐项覆盖。 |
| T15 | 部分 | 重用命令 ID、不同请求冲突及不重复写入测试通过；相同 ID 并发竞态次数未独立压力验证。 |
| T16 | 部分 | 历史审计重放不依赖当前点位的实现/既有测试；删除后所有结果状态重放场景未全覆盖。 |
| T17 | 部分 | Writing/Unknown 审计恢复和审计失败保护已有实现；进程硬崩溃与审计存储故障组合未全注入。 |
| T18 | 部分 | 连续 A/B 更新、旧操作终结、目标代际保护测试通过；更新失败后删除等完整竞态未全覆盖。 |
| T19 | 部分 | 持久最新代际、条件状态迁移、后台重复扫描测试通过；真实 API 与恢复 Worker 并发注入未全覆盖。 |
| T20 | 通过 | SQLite BeginTransaction BUSY 时配置和可靠队列原样保留测试通过。 |
| T21 | 部分 | 删除墓碑、释放后幂等清理逻辑已实现；提交后崩溃及清理失败重启专测未完成。 |
| T22 | 部分 | 可靠消息通道版本校验与旧配置操作 supersede 测试通过；删除后旧代际迟到消息组合未完全覆盖。 |
| T23 | 部分 | 202/终态解析、有界轮询、刷新恢复和实时状态展示已测契约；浏览器端实际交互测试未配置。 |
| T24 | 部分 | 命令 ID/设备/点位响应隔离及页面接线断言通过；真实页面异步竞态仍需组件测试运行器。 |
| T25 | 部分 | sessionStorage 刷新、有效期和退出清理契约测试通过；真实关闭弹窗、账号切换及按钮重试 UI 未端到端验证。 |
| T26 | 部分 | 数据库所在目录容量检查及边界测试通过；Linux 挂载、权限和低容量由 Linux runner 补验。 |
| T27 | 部分 | Modbus 地址、位索引和类型边界测试通过；整字 Bool 外部主站竞争及现场读改写能力未验证。 |
| T28 | 部分 | 本地 MQTT 测试覆盖离线入队/恢复及 1000 条确认；独立 Broker 上重启、唯一 ID、最终队列清零仍需跑完整专测。 |
| T29 | 部分 | 非法可靠通道隔离、WebSocket发送/共享 Topic 测试通过；所有无 ACK 可靠模式排列未单独验收。 |
| T30 | 通过 | 真实 API 子进程验证匿名/Key/错误 Key、带点号路由、方法限制和管理 API 鉴权隔离。 |
| T31 | 部分 | Worker 异常退出/恢复、资源释放和隔离基础回归通过；释放失败与所有代际组合未全注入。 |
| T32 | 部分 | 慢通道初始化不阻塞入口、关闭等待与取消测试通过；全局极限停止时序仍需目标部署环境验证。 |
| T33 | 阻塞 | 本机未安装 Docker CLI，无法执行无缓存镜像构建、健康检查、数据卷重启和容器停止；Ubuntu CI smoke job 已添加但尚未触发。 |
| T34 | 通过 | 前端 10/10 测试、vue-tsc 类型检查、生产构建通过。 |
| T35 | 通过 | Git 跟踪的差异未触及井场静态服务、目录映射或页面源文件。 |
| T36 | 未运行 | 72 小时稳定性、真实 PLC/RTU/RS485 现场验证未执行；必须由授权现场人员按安全计划完成。 |

## 当前发布阻塞

1. 推送本分支后等待 `release-validation.yml` 的 Windows/Linux 两套门禁和 Docker smoke 全绿；本轮未推送，所以尚无远端 runner 证据。
2. 本地 Docker 不可用，Docker 镜像 ID、容器运行日志和重启证据尚不存在。
3. T36 需要目标硬件、现场许可及连续运行时间，不能由模拟器代替。

完成这些外部门禁前，软件可以作为 RC 候选构建验证，不应标记为生产控制已验收。
