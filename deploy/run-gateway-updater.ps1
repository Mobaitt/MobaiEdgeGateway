# 业务说明：以明确的配置文件启动升级代理，并将轮询和部署结果追加到本机日志。
param(
    [Parameter(Mandatory = $true)][string]$UpdaterDllPath,
    [Parameter(Mandatory = $true)][string]$ConfigPath
)

$ErrorActionPreference = 'Stop'
$UpdaterDllPath = (Resolve-Path -LiteralPath $UpdaterDllPath).Path
$ConfigPath = (Resolve-Path -LiteralPath $ConfigPath).Path
$LogPath = Join-Path (Split-Path -Parent $ConfigPath) 'updater.log'

# 代理自身负责签名验证和升级状态流转；此包装脚本只固定配置路径并保留运行日志。
& dotnet $UpdaterDllPath --config $ConfigPath *>> $LogPath
exit $LASTEXITCODE
