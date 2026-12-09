# Install the locally built dist\vs-mcp.vsix (run .\build.ps1 first).
# Same switches as scripts\Install-VsMcp.ps1: -SkipVsix, -SkipClaude, -Uninstall.
[CmdletBinding()]
param([switch]$SkipVsix, [switch]$SkipClaude, [switch]$Uninstall)

& (Join-Path $PSScriptRoot 'scripts\Install-VsMcp.ps1') `
    -VsixPath (Join-Path $PSScriptRoot 'dist\vs-mcp.vsix') `
    -SkipVsix:$SkipVsix -SkipClaude:$SkipClaude -Uninstall:$Uninstall
