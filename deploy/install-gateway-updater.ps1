# 业务说明：校验升级代理运行环境并注册为系统启动任务，使网关重启后能继续领取更新任务。
param(
    [Parameter(Mandatory = $true)][string]$UpdaterDllPath,
    [Parameter(Mandatory = $true)][string]$ConfigPath,
    [string]$TaskName = 'MobaiEdgeGatewayUpdater'
)

$ErrorActionPreference = 'Stop'

# 先解析并固定程序、配置的绝对路径，避免计划任务受当前工作目录变化影响。
$UpdaterDllPath = (Resolve-Path -LiteralPath $UpdaterDllPath).Path
$ConfigPath = (Resolve-Path -LiteralPath $ConfigPath).Path
$RunnerScriptPath = Join-Path $PSScriptRoot 'run-gateway-updater.ps1'
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw '未找到 .NET 10 Runtime。请安装运行时后再注册更新代理。'
}
$runtimeList = (& dotnet --list-runtimes) -join [Environment]::NewLine
if ($LASTEXITCODE -ne 0 -or $runtimeList -notmatch 'Microsoft\.NETCore\.App 10\.') {
    throw '未找到 .NET 10 Runtime。请安装运行时后再注册更新代理。'
}

$arguments = '-NoProfile -ExecutionPolicy Bypass -File "{0}" -UpdaterDllPath "{1}" -ConfigPath "{2}"' -f $RunnerScriptPath, $UpdaterDllPath, $ConfigPath
$action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument $arguments -WorkingDirectory (Split-Path -Parent $UpdaterDllPath)
$trigger = New-ScheduledTaskTrigger -AtStartup
$principal = New-ScheduledTaskPrincipal -UserId 'NT AUTHORITY\SYSTEM' -LogonType ServiceAccount -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1) -ExecutionTimeLimit ([TimeSpan]::Zero)

Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
Start-ScheduledTask -TaskName $TaskName
Write-Host "更新代理计划任务已注册并启动：$TaskName" -ForegroundColor Green
Write-Host '请确认 SYSTEM 账户具有 Docker Engine 访问权，并限制配置文件读取权限。' -ForegroundColor Yellow
