param(
    [Parameter(Mandatory = $true)][string]$UpdaterDllPath,
    [Parameter(Mandatory = $true)][string]$ConfigPath
)

$ErrorActionPreference = 'Stop'
$UpdaterDllPath = (Resolve-Path -LiteralPath $UpdaterDllPath).Path
$ConfigPath = (Resolve-Path -LiteralPath $ConfigPath).Path
$LogPath = Join-Path (Split-Path -Parent $ConfigPath) 'updater.log'

& dotnet $UpdaterDllPath --config $ConfigPath *>> $LogPath
exit $LASTEXITCODE
