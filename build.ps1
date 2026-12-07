<#
.SYNOPSIS
  Tests and publishes Attention MCP: server into .\dist (registered in ~/.copilot/mcp-config.json),
  host into .\dist\host. A running host is asked to exit first and restarted afterwards.
  Server files locked by running MCP sessions are renamed aside (*.old) so the update still lands;
  existing sessions keep the old build until restarted, new sessions get the new one.
#>
param([switch]$SkipTests)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$dist = Join-Path $PSScriptRoot 'dist'
$hostDir = Join-Path $dist 'host'
$serverExe = Join-Path $dist 'AttentionMcp.Server.exe'
$staging = Join-Path $PSScriptRoot 'obj\publish-server'

if (-not $SkipTests) {
    dotnet test tests\AttentionMcp.Tests -nologo -v q
    if ($LASTEXITCODE) { throw 'Tests failed.' }
}

# Leftovers from previous updates that are no longer locked.
Get-ChildItem $dist -Filter '*.old*' -File -ErrorAction SilentlyContinue | Remove-Item -ErrorAction SilentlyContinue

if (Test-Path $serverExe) { & $serverExe stop-host | Out-Null }
Get-Process AttentionMcp.Host -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -like "$dist\*" } |
    ForEach-Object { $_.WaitForExit(5000) | Out-Null }

dotnet publish src\AttentionMcp.Host -c Release -o $hostDir -nologo -v q
if ($LASTEXITCODE) { throw 'Publish of the host failed.' }

Remove-Item $staging -Recurse -Force -ErrorAction SilentlyContinue
dotnet publish src\AttentionMcp.Server -c Release -o $staging -nologo -v q
if ($LASTEXITCODE) { throw 'Publish of the server failed.' }

$stamp = Get-Date -Format 'yyyyMMddHHmmss'
foreach ($file in Get-ChildItem $staging -File) {
    $target = Join-Path $dist $file.Name
    try {
        Copy-Item $file.FullName $target -Force
    } catch [System.IO.IOException] {
        # Running executables/DLLs can be renamed but not overwritten.
        Rename-Item $target "$($file.Name).old$stamp"
        Copy-Item $file.FullName $target -Force
    }
}

& $serverExe ping --start | Out-Null
Write-Host "Published to $dist (host restarted)."
