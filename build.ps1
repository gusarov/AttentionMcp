<#
.SYNOPSIS
  Tests and publishes Attention MCP into .\dist (the path registered in ~/.copilot/mcp-config.json).
  A running host is asked to exit first so its files can be replaced.
#>
param([switch]$SkipTests)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$dist = Join-Path $PSScriptRoot 'dist'

if (-not $SkipTests) {
    dotnet test tests\AttentionMcp.Tests -nologo -v q
    if ($LASTEXITCODE) { throw 'Tests failed.' }
}

$server = Join-Path $dist 'AttentionMcp.Server.exe'
if (Test-Path $server) {
    & $server stop-host | Out-Null
    $hostExe = Join-Path $dist 'AttentionMcp.Host.exe'
    Get-Process AttentionMcp.Host -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -eq $hostExe } |
        ForEach-Object { $_.WaitForExit(5000) | Out-Null }
}

foreach ($project in 'src\AttentionMcp.Server', 'src\AttentionMcp.Host') {
    dotnet publish $project -c Release -o $dist -nologo -v q
    if ($LASTEXITCODE) { throw "Publish of $project failed." }
}
Write-Host "Published to $dist"
