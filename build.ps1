<#
.SYNOPSIS
  Tests and publishes Attention MCP: server into .\dist (registered in ~/.copilot/mcp-config.json),
  host into .\dist\host. A running host is asked to exit first so its files can be replaced.
  The server is skipped (with a warning) while running MCP sessions keep it locked.
#>
param([switch]$SkipTests)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$dist = Join-Path $PSScriptRoot 'dist'
$hostDir = Join-Path $dist 'host'
$serverExe = Join-Path $dist 'AttentionMcp.Server.exe'

if (-not $SkipTests) {
    dotnet test tests\AttentionMcp.Tests -nologo -v q
    if ($LASTEXITCODE) { throw 'Tests failed.' }
}

if (Test-Path $serverExe) { & $serverExe stop-host | Out-Null }
Get-Process AttentionMcp.Host -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -like "$dist\*" } |
    ForEach-Object { $_.WaitForExit(5000) | Out-Null }

dotnet publish src\AttentionMcp.Host -c Release -o $hostDir -nologo -v q
if ($LASTEXITCODE) { throw 'Publish of the host failed.' }

$serverInUse = Get-Process AttentionMcp.Server -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $serverExe }
if ($serverInUse) {
    Write-Warning "Server is in use by $(@($serverInUse).Count) MCP session(s); skipped. Close them and re-run to update the server."
} else {
    dotnet publish src\AttentionMcp.Server -c Release -o $dist -nologo -v q
    if ($LASTEXITCODE) { throw 'Publish of the server failed.' }
}

& $serverExe ping --start | Out-Null
Write-Host "Published to $dist (host restarted)."
