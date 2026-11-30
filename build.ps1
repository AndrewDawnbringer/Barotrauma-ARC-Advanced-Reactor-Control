# Builds the client and server plugin DLLs into mod\Windows\Client and mod\Windows\Server.
# Compiles against the official FakeFish reference assemblies from NuGet
# (Barotrauma.ReferenceAssemblies.Vanilla and .Libraries, 1.15.33.2).
# A game install is not required to compile. To copy the result into LocalMods, run deploy.ps1.

$ErrorActionPreference = 'Stop'

$RepoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path

foreach ($proj in @(
    (Join-Path $RepoRoot 'src\Client\ARCClient.csproj'),
    (Join-Path $RepoRoot 'src\Server\ARCServer.csproj')
)) {
    & dotnet build $proj -c Release
    if ($LASTEXITCODE -ne 0) { throw "Build failed: $proj" }
}
Write-Host 'Build OK.'
