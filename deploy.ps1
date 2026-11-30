# Mirrors the repo mod\ folder into the Barotrauma LocalMods target.
# WARNING: robocopy /MIR deletes anything in the destination that is not in the source.
# Only run this if the repo is the canonical source and LocalMods has no
# changes that exist only there.
#
# Destination is resolved in this order:
#   1) the ARC_DEPLOY_DIR environment variable
#   2) ModDeployDir in UserBuildData.props
#   3) GameDir or BAROTRAUMA_DIR + LocalMods\Advanced Reactor Control

$ErrorActionPreference = 'Stop'

$RepoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$Source = Join-Path $RepoRoot 'mod'

function Get-UserBuildProp {
    param([string]$Name)
    $propsPath = Join-Path $RepoRoot 'UserBuildData.props'
    if (-not (Test-Path -LiteralPath $propsPath)) { return $null }
    [xml]$xml = Get-Content -LiteralPath $propsPath -Raw -Encoding UTF8
    $node = $xml.Project.PropertyGroup.$Name
    if ([string]::IsNullOrWhiteSpace($node)) { return $null }
    return [string]$node
}

if (-not (Test-Path -LiteralPath $Source)) {
    throw "Source folder not found: $Source"
}

# An empty (not yet implemented) mod must not be deployed: the game would error without filelist.xml.
if (-not (Test-Path -LiteralPath (Join-Path $Source 'filelist.xml'))) {
    throw "No filelist.xml in the mod folder, deploy aborted: $Source"
}

$Destination = $env:ARC_DEPLOY_DIR
if ([string]::IsNullOrWhiteSpace($Destination)) {
    $Destination = Get-UserBuildProp 'ModDeployDir'
}
if ([string]::IsNullOrWhiteSpace($Destination)) {
    $gameDir = $env:BAROTRAUMA_DIR
    if ([string]::IsNullOrWhiteSpace($gameDir)) {
        $gameDir = Get-UserBuildProp 'GameDir'
    }
    if (-not [string]::IsNullOrWhiteSpace($gameDir)) {
        $Destination = Join-Path $gameDir 'LocalMods\Advanced Reactor Control'
    }
}
if ([string]::IsNullOrWhiteSpace($Destination)) {
    throw "The LocalMods destination is not set. Set the ARC_DEPLOY_DIR environment variable, or copy UserBuildData.props.example to UserBuildData.props and fill in ModDeployDir."
}

Write-Host "Source: $Source"
Write-Host "Target: $Destination"
$confirm = Read-Host 'Mirror to the LocalMods folder? (yes/no)'
if ($confirm -ne 'yes') {
    Write-Host 'Aborted.'
    exit 1
}

New-Item -ItemType Directory -Force -Path $Destination | Out-Null
& robocopy $Source $Destination /MIR /COPY:DAT /DCOPY:DAT /R:2 /W:1 /FFT
$code = $LASTEXITCODE
if ($code -ge 8) {
    throw "robocopy failed with code $code"
}
Write-Host "Done. robocopy code: $code"
