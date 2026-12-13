# 业务说明：部署网关容器并保护本地配置数据；新版本未通过就绪检查时自动恢复到上一容器。
param(
    [string]$Image,
    [switch]$NoCache,
    [switch]$Rollback
)

$ErrorActionPreference = 'Stop'

$ProjectRoot = Split-Path -Parent $PSCommandPath
Set-Location $ProjectRoot
$RemoteImage = if ([string]::IsNullOrWhiteSpace($Image)) { '' } else { $Image.Trim() }
if ($RemoteImage -and $RemoteImage -notmatch '^[a-z0-9][a-z0-9.-]*(?::[0-9]+)?/[a-z0-9][a-z0-9._/-]*@sha256:[a-f0-9]{64}$') {
    throw '远程更新镜像必须是带完整 sha256 digest 的 OCI 镜像地址。'
}
if ($Rollback -and ($RemoteImage -or $NoCache)) {
    throw '回滚模式不能与镜像地址或 --no-cache 同时使用。'
}
if ($NoCache -and $RemoteImage) {
    throw '--no-cache 只适用于本地构建模式。'
}

$ImagePrefix = 'mobai-edge-gateway'
$ContainerName = 'mobai-edge-gateway'
$PreviousContainerName = "$ContainerName-previous"
$DataVolume = 'mobai-edge-gateway-data'
$OutputVolume = 'mobai-edge-gateway-output'
# Docker 的强制终止宽限覆盖网关 120 秒预算和宿主 15 秒收尾空间。
$StopGracePeriodSeconds = 150
$Port = if ([string]::IsNullOrWhiteSpace($env:EDGE_GATEWAY_PORT)) { '5000' } else { $env:EDGE_GATEWAY_PORT }
$DemoModeEnabled = if ([string]::IsNullOrWhiteSpace($env:DEMO_MODE_ENABLED)) { 'true' } else { $env:DEMO_MODE_ENABLED }
$EnvironmentFile = if ([string]::IsNullOrWhiteSpace($env:EDGE_GATEWAY_ENV_FILE)) { Join-Path $ProjectRoot 'deploy\gateway.env' } else { [System.IO.Path]::GetFullPath($env:EDGE_GATEWAY_ENV_FILE, $ProjectRoot) }
$EnvironmentFileWasConfigured = -not [string]::IsNullOrWhiteSpace($env:EDGE_GATEWAY_ENV_FILE)
$HealthTimeoutSeconds = if ([string]::IsNullOrWhiteSpace($env:EDGE_GATEWAY_HEALTH_TIMEOUT)) { 180 } else { [int]$env:EDGE_GATEWAY_HEALTH_TIMEOUT }
if ($HealthTimeoutSeconds -lt 30 -or $HealthTimeoutSeconds -gt 3600) {
    throw 'EDGE_GATEWAY_HEALTH_TIMEOUT 必须在 30 到 3600 秒之间。'
}

# 统一执行 Docker 命令并将失败转换为部署异常，避免后续步骤在不完整状态下继续。
function Invoke-Docker {
    param([Parameter(Mandatory = $true)][string[]]$Arguments)
    & docker @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "Docker 命令执行失败：docker $($Arguments -join ' ')"
    }
}

# 检查目标容器是否存在，用于决定首次安装、升级和回滚路径。
function Test-ContainerExists {
    param([Parameter(Mandatory = $true)][string]$Name)
    & docker container inspect $Name *> $null
    return $LASTEXITCODE -eq 0
}

# 等待容器通过网关就绪检查，确保数据库和必要服务已可用后再切换版本。
function Wait-ForHealthy {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][int]$TimeoutSeconds
    )

    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    while ([DateTime]::UtcNow -lt $deadline) {
        $state = (& docker inspect --format '{{.State.Status}}' $Name 2>$null)
        if ($LASTEXITCODE -ne 0 -or $state -ne 'running') {
            return $false
        }

        $health = (& docker inspect --format '{{if .State.Health}}{{.State.Health.Status}}{{else}}none{{end}}' $Name 2>$null)
        if ($LASTEXITCODE -eq 0 -and $health -eq 'healthy') {
            return $true
        }
        if ($LASTEXITCODE -eq 0 -and $health -eq 'none') {
            & docker exec $Name curl --fail --silent --max-time 3 http://127.0.0.1:5000/health/ready *> $null
            if ($LASTEXITCODE -eq 0) {
                return $true
            }
        }
        if ($health -eq 'unhealthy') {
            return $false
        }
        Start-Sleep -Seconds 3
    }

    return $false
}

# 删除未通过验证的新容器并恢复上一版本；只有旧容器重新就绪才报告回滚成功。
function Restore-PreviousContainer {
    if (Test-ContainerExists -Name $ContainerName) {
        Invoke-Docker -Arguments @('container', 'rm', '--force', $ContainerName)
    }
    if (-not (Test-ContainerExists -Name $PreviousContainerName)) {
        return $false
    }

    Invoke-Docker -Arguments @('container', 'rename', $PreviousContainerName, $ContainerName)
    Invoke-Docker -Arguments @('start', $ContainerName)
    if (-not (Wait-ForHealthy -Name $ContainerName -TimeoutSeconds $HealthTimeoutSeconds)) {
        return $false
    }

    $previousImageId = (& docker inspect --format '{{.Image}}' $ContainerName).Trim()
    if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($previousImageId)) {
        Invoke-Docker -Arguments @('image', 'tag', $previousImageId, ($ImagePrefix + ':latest'))
    }
    return $true
}

# 所有部署模式都必须先确认 Docker Engine 可用；远程更新和本机构建共用后续切换流程。
if (-not (Get-Command docker -ErrorAction SilentlyContinue)) {
    throw '未找到 Docker，请先安装 Docker。'
}
Invoke-Docker -Arguments @('version', '--format', '{{.Server.Version}}')

# 用户请求回滚时只切回已保留的上一容器，不执行拉取或构建。
if ($Rollback) {
    if (-not (Test-ContainerExists -Name $PreviousContainerName)) {
        throw "没有可回滚的容器：$PreviousContainerName"
    }
    if (-not (Restore-PreviousContainer)) {
        throw '回滚后的网关未通过就绪检查，请查看容器日志。'
    }
    Write-Host "已回滚到上一版本：$ContainerName" -ForegroundColor Green
    return
}

$BuildId = [DateTime]::UtcNow.ToString('yyyyMMddHHmmss')
# 远程更新只运行已通过代理签名验证且以 digest 固定的镜像。
if ($RemoteImage) {
    $ImageTag = $RemoteImage
    $Commit = $RemoteImage.Substring($RemoteImage.LastIndexOf('@') + 1)
    Write-Host "创建或复用数据卷：$DataVolume、$OutputVolume" -ForegroundColor Cyan
    Invoke-Docker -Arguments @('volume', 'create', $DataVolume)
    Invoke-Docker -Arguments @('volume', 'create', $OutputVolume)
    Write-Host "拉取签名发布指定的摘要镜像：$ImageTag" -ForegroundColor Cyan
    Invoke-Docker -Arguments @('pull', $ImageTag)

    if (Test-ContainerExists -Name $ContainerName) {
        $activeImage = (& docker inspect --format '{{.Config.Image}}' $ContainerName 2>$null).Trim()
        if ($LASTEXITCODE -eq 0 -and $activeImage -eq $ImageTag -and
            (Wait-ForHealthy -Name $ContainerName -TimeoutSeconds $HealthTimeoutSeconds)) {
            Write-Output 'REMOTE_UPDATE_RESULT=applied'
            return
        }
    }
}
# 本地部署要求干净工作区，并从指定分支构建不可变提交镜像。
else {
    if (-not (Get-Command git -ErrorAction SilentlyContinue)) {
        throw '未找到 Git，请先安装 Git。'
    }
    $WorkingTreeChanges = (& git status --porcelain)
    if ($LASTEXITCODE -ne 0) {
        throw '无法读取 Git 工作区状态。'
    }
    if (-not [string]::IsNullOrWhiteSpace(($WorkingTreeChanges -join ''))) {
        throw '工作区存在未提交的改动。为避免部署非预期代码，请先提交或清理改动后再部署。'
    }

    Write-Host '拉取最新代码：origin/master' -ForegroundColor Cyan
    & git pull --ff-only origin master
    if ($LASTEXITCODE -ne 0) {
        throw '拉取代码失败，已停止部署。请检查 Git 凭据、分支状态和网络连接。'
    }

    $Commit = (& git rev-parse --short=12 HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($Commit)) {
        throw '无法确定待部署的 Git 提交。'
    }
    $ImageTag = '{0}:{1}-{2}' -f $ImagePrefix, $Commit, $BuildId

    Write-Host "创建或复用数据卷：$DataVolume、$OutputVolume" -ForegroundColor Cyan
    Invoke-Docker -Arguments @('volume', 'create', $DataVolume)
    Invoke-Docker -Arguments @('volume', 'create', $OutputVolume)

    $BuildArguments = @('build', '--tag', $ImageTag)
    if ($NoCache) {
        $BuildArguments += '--no-cache'
    }
    $BuildArguments += '.'
    Write-Host "构建不可变版本镜像：$ImageTag" -ForegroundColor Cyan
    Invoke-Docker -Arguments $BuildArguments
}

# 切换前记录每一步状态，以便异常路径判断应启动旧容器、恢复旧容器名或清理新容器。
$OldContainerMoved = $false
$OldContainerStopped = $false
$NewContainerStarted = $false
try {
    if (Test-ContainerExists -Name $ContainerName) {
        if (-not (Wait-ForHealthy -Name $ContainerName -TimeoutSeconds $HealthTimeoutSeconds)) {
            throw '当前容器未通过就绪检查。为保留现有状态，本次部署已停止。'
        }
        & docker exec $ContainerName sh -c 'test -f /data/gateway.db' *> $null
        if ($LASTEXITCODE -eq 0) {
            Invoke-Docker -Arguments @('exec', $ContainerName, 'dotnet', 'EdgeGateway.WebApi.dll', '--backup-db', '/data/gateway.db', ("/data/gateway.before-{0}.db" -f $BuildId))
        }
        & docker exec $ContainerName sh -c 'test -f /data/message-queue.db' *> $null
        if ($LASTEXITCODE -eq 0) {
            Invoke-Docker -Arguments @('exec', $ContainerName, 'dotnet', 'EdgeGateway.WebApi.dll', '--backup-db', '/data/message-queue.db', ("/data/message-queue.before-{0}.db" -f $BuildId))
        }
        if (Test-ContainerExists -Name $PreviousContainerName) {
            Invoke-Docker -Arguments @('container', 'rm', '--force', $PreviousContainerName)
        }
        Invoke-Docker -Arguments @('stop', '--time', "$StopGracePeriodSeconds", $ContainerName)
        $OldContainerStopped = $true
        Invoke-Docker -Arguments @('container', 'rename', $ContainerName, $PreviousContainerName)
        $OldContainerMoved = $true
    }

    $PortMapping = '{0}:5000' -f $Port
    Write-Host "启动新版本：$ContainerName，端口映射 $PortMapping" -ForegroundColor Cyan
    if ($EnvironmentFileWasConfigured -and -not (Test-Path -LiteralPath $EnvironmentFile -PathType Leaf)) {
        throw "EDGE_GATEWAY_ENV_FILE 指定的文件不存在：$EnvironmentFile"
    }

    $DockerRunArguments = @(
        'run', '-d',
        '--name', $ContainerName,
        '--stop-timeout', "$StopGracePeriodSeconds",
        '--restart', 'unless-stopped',
        '--label', "mobai-edge-gateway.commit=$Commit",
        '--publish', $PortMapping,
        '--env', 'ASPNETCORE_ENVIRONMENT=Production',
        '--env', 'ASPNETCORE_URLS=http://+:5000',
        '--env', 'Database__ConnectionString=Data Source=/data/gateway.db',
        '--env', "DemoMode__Enabled=$DemoModeEnabled",
        '--volume', ($DataVolume + ':/data'),
        '--volume', ($OutputVolume + ':/app/output')
    )
    if (Test-Path -LiteralPath $EnvironmentFile -PathType Leaf) {
        $DockerRunArguments += @('--env-file', $EnvironmentFile)
    }
    $DockerRunArguments += $ImageTag
    Invoke-Docker -Arguments $DockerRunArguments
    $NewContainerStarted = $true

    if (-not (Wait-ForHealthy -Name $ContainerName -TimeoutSeconds $HealthTimeoutSeconds)) {
        $logs = (& docker logs --tail 80 $ContainerName 2>&1) -join [Environment]::NewLine
        throw "新版本未通过就绪检查。容器日志：$([Environment]::NewLine)$logs"
    }

    Invoke-Docker -Arguments @('image', 'tag', $ImageTag, ($ImagePrefix + ':latest'))
    Write-Host "部署完成。回滚版本保留在容器：$PreviousContainerName" -ForegroundColor Green
    Write-Host "访问地址：http://localhost:$Port" -ForegroundColor Green
    if ($RemoteImage) {
        Write-Output 'REMOTE_UPDATE_RESULT=applied'
    }
}
catch {
    $deploymentError = $_
    $remoteResult = 'failed'
    if ($OldContainerMoved) {
        try {
            if (-not (Restore-PreviousContainer)) {
                throw '旧版本恢复后也未通过就绪检查。'
            }
            Write-Warning '新版本部署失败，已自动恢复上一版本。'
            $remoteResult = 'rolled-back'
        }
        catch {
            Write-Warning "自动回滚失败：$($_.Exception.Message)"
            $remoteResult = 'rollback-failed'
        }
    }
    elseif ($OldContainerStopped -and (Test-ContainerExists -Name $ContainerName)) {
        try {
            Invoke-Docker -Arguments @('start', $ContainerName)
            if (Wait-ForHealthy -Name $ContainerName -TimeoutSeconds $HealthTimeoutSeconds) {
                $remoteResult = 'rolled-back'
            }
            else {
                $remoteResult = 'rollback-failed'
            }
        }
        catch {
            $remoteResult = 'rollback-failed'
        }
    }
    elseif ($NewContainerStarted -and (Test-ContainerExists -Name $ContainerName)) {
        try {
            Invoke-Docker -Arguments @('container', 'rm', '--force', $ContainerName)
        }
        catch {
            $remoteResult = 'rollback-failed'
        }
    }
    if ($RemoteImage) {
        Write-Output "REMOTE_UPDATE_RESULT=$remoteResult"
    }
    throw $deploymentError
}
