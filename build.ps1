# Builds the client and server plugin DLLs into mod\Windows\Client and mod\Windows\Server.
# Requires a .NET SDK that can target net8.0 (8.x or newer).
# The game DLLs are compile-time references only; they are not copied or committed.
#
# GameDir is resolved in this order:
#   1) the BAROTRAUMA_DIR environment variable
#   2) GameDir in UserBuildData.props (see UserBuildData.props.example)

$ErrorActionPreference = 'Stop'

$RepoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path

function Get-UserBuildProp {
    param([string]$Name)
    $propsPath = Join-Path $RepoRoot 'UserBuildData.props'
    if (-not (Test-Path -LiteralPath $propsPath)) { return $null }
    [xml]$xml = Get-Content -LiteralPath $propsPath -Raw -Encoding UTF8
    $node = $xml.Project.PropertyGroup.$Name
    if ([string]::IsNullOrWhiteSpace($node)) { return $null }
    return [string]$node
}

$GameDir = $env:BAROTRAUMA_DIR
if ([string]::IsNullOrWhiteSpace($GameDir)) {
    $GameDir = Get-UserBuildProp 'GameDir'
}
if ([string]::IsNullOrWhiteSpace($GameDir)) {
    throw "The game folder is not set. Set the BAROTRAUMA_DIR environment variable, or copy UserBuildData.props.example to UserBuildData.props and fill in GameDir."
}
if (-not (Test-Path -LiteralPath (Join-Path $GameDir 'Barotrauma.dll'))) {
    throw "Barotrauma.dll was not found in $GameDir"
}

$projects = @(
    (Join-Path $RepoRoot 'src\Client\ARCClient.csproj'),
    (Join-Path $RepoRoot 'src\Server\ARCServer.csproj')
) | Where-Object { Test-Path -LiteralPath $_ }

if ($projects.Count -eq 0) {
    Write-Host 'There is no C# project in src yet, so there is nothing to build.'
    exit 0
}

foreach ($proj in $projects) {
    & dotnet build $proj -c Release "-p:GameDir=$GameDir"
    if ($LASTEXITCODE -ne 0) { throw "Build failed: $proj" }
}
Write-Host 'Build OK.'
