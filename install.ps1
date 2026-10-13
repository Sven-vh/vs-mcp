# Install the locally built dist\VsMcpDebugger.vsix (run .\build.ps1 first).
# Same switches as scripts\Install-VsMcpDebugger.ps1: -SkipVsix, -SkipClaude, -Uninstall.
[CmdletBinding()]
param([switch]$SkipVsix, [switch]$SkipClaude, [switch]$Uninstall)

& (Join-Path $PSScriptRoot 'scripts\Install-VsMcpDebugger.ps1') `
    -VsixPath (Join-Path $PSScriptRoot 'dist\VsMcpDebugger.vsix') `
    -SkipVsix:$SkipVsix -SkipClaude:$SkipClaude -Uninstall:$Uninstall
