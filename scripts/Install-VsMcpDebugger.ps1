<#
.SYNOPSIS
    Installs the MCP Debugger for Visual Studio 2022/2026 and connects it to Claude Code.

.DESCRIPTION
    1. Gets VsMcpDebugger.vsix (from -VsixPath, or the latest GitHub release of -Repo).
    2. Installs it into Visual Studio 2022 and 2026 (all editions found). Visual Studio must be closed.
    3. Extracts the bundled bridge to %LOCALAPPDATA%\VsMcpDebugger\bridge\VsMcpBridge.exe.
    4. Registers it with Claude Code as the user-scope MCP server "vs-debugger".
    5. Installs the bundled Claude skill to %USERPROFILE%\.claude\skills\vs-debugger.

    Safe to run again (updates in place). Steps 3-5 also work while Visual Studio is open
    (-SkipVsix), so an agent can connect itself first and let the user restart VS later.

.EXAMPLE
    .\Install-VsMcpDebugger.ps1
.EXAMPLE
    .\Install-VsMcpDebugger.ps1 -VsixPath .\VsMcpDebugger.vsix
.EXAMPLE
    .\Install-VsMcpDebugger.ps1 -SkipVsix        # Visual Studio is open: only bridge + Claude Code + skill
.EXAMPLE
    .\Install-VsMcpDebugger.ps1 -Uninstall
#>
[CmdletBinding()]
param(
    [string]$VsixPath,
    [string]$Repo = 'Sven-vh/VsMcpDebugger',
    [switch]$SkipVsix,
    [switch]$SkipClaude,
    [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
$extensionId = 'VsMcpDebugger.5E3A9C21-7B4D-4F8E-A1C6-2D9B8E7F4A10'
$serverName  = 'vs-debugger'
$bridgeDir   = Join-Path $env:LOCALAPPDATA 'VsMcpDebugger\bridge'
$bridgeExe   = Join-Path $bridgeDir 'VsMcpBridge.exe'
$skillDir    = Join-Path $env:USERPROFILE '.claude\skills\vs-debugger'

function Write-Step([string]$text) { Write-Host "==> $text" -ForegroundColor Cyan }
function Write-Ok([string]$text) { Write-Host "    $text" -ForegroundColor Green }
function Write-Note([string]$text) { Write-Host "    $text" -ForegroundColor Yellow }

function Get-VsInstances {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (-not (Test-Path $vswhere)) { return @() }
    $json = & $vswhere -products * -version '[17.0,19.0)' -format json
    if (-not $json) { return @() }
    @($json | ConvertFrom-Json | Where-Object { Test-Path (Join-Path $_.installationPath 'Common7\IDE\VSIXInstaller.exe') })
}

function Test-VsRunning {
    @(Get-CimInstance Win32_Process -Filter "Name='devenv.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -notmatch '(?i)rootsuffix' }).Count -gt 0
}

function Invoke-Claude([string]$arguments) {
    # Through cmd: works for claude.exe and npm's claude.cmd, and stderr does not trip 'Stop'.
    $out = cmd /c "claude $arguments 2>&1"
    return @{ Code = $LASTEXITCODE; Output = ($out -join "`n") }
}

# ------------------------------------------------------------------ uninstall
if ($Uninstall) {
    if (-not $SkipVsix) {
        if (Test-VsRunning) { throw 'Close Visual Studio first, then run this again.' }
        foreach ($vs in Get-VsInstances) {
            Write-Step "Removing the extension from $($vs.displayName)"
            $installer = Join-Path $vs.installationPath 'Common7\IDE\VSIXInstaller.exe'
            Start-Process $installer -ArgumentList @('/quiet', "/instanceIds:$($vs.instanceId)", "/uninstall:$extensionId") -Wait | Out-Null
        }
    }
    if (-not $SkipClaude -and (Get-Command claude -ErrorAction SilentlyContinue)) {
        Invoke-Claude "mcp remove --scope user $serverName" | Out-Null
        Write-Ok "Removed MCP server '$serverName' from Claude Code."
    }
    if (Test-Path $skillDir) { Remove-Item $skillDir -Recurse -Force; Write-Ok 'Removed the Claude skill.' }
    if (Test-Path $bridgeDir) { Remove-Item $bridgeDir -Recurse -Force -ErrorAction SilentlyContinue; Write-Ok 'Removed the bridge.' }
    return
}

# ------------------------------------------------------------------ get the VSIX
$temp = Join-Path $env:TEMP ('VsMcpDebugger-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temp | Out-Null
if ($VsixPath) {
    $vsix = (Resolve-Path $VsixPath).Path
} else {
    Write-Step "Downloading the latest release of $Repo"
    $vsix = Join-Path $temp 'VsMcpDebugger.vsix'
    $url = "https://github.com/$Repo/releases/latest/download/VsMcpDebugger.vsix"
    try {
        Invoke-WebRequest -Uri $url -OutFile $vsix -UseBasicParsing
    } catch {
        $downloadError = $_.Exception.Message
        # A private fork: the GitHub CLI can download with the user's GitHub login.
        if (Get-Command gh -ErrorAction SilentlyContinue) {
            & gh release download --repo $Repo --pattern 'VsMcpDebugger.vsix' --dir $temp --clobber
            if ($LASTEXITCODE -ne 0) { throw "Download failed (${url}: $downloadError), and 'gh release download' failed too. Download the .vsix from https://github.com/$Repo/releases/latest by hand and pass -VsixPath." }
        } else {
            throw "Download failed ($url): $downloadError. Download the .vsix from https://github.com/$Repo/releases/latest by hand and pass -VsixPath."
        }
    }
    Write-Ok $vsix
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
function Expand-FromVsix([string]$prefix, [string]$destination) {
    $zip = [IO.Compression.ZipFile]::OpenRead($vsix)
    try {
        $entries = @($zip.Entries | Where-Object { $_.FullName.StartsWith($prefix) -and $_.Name })
        if ($entries.Count -eq 0) { throw "$prefix not found in $vsix" }
        New-Item -ItemType Directory -Force -Path $destination | Out-Null
        Get-ChildItem $destination -Filter '*.old-*' -ErrorAction SilentlyContinue | Remove-Item -ErrorAction SilentlyContinue
        foreach ($e in $entries) {
            $target = Join-Path $destination $e.Name
            if (Test-Path $target) {
                # A running Claude Code session locks the bridge exe, but a running exe can be renamed:
                # move it aside (the session keeps using it) and put the new one in place.
                Rename-Item $target ("$($e.Name).old-" + [DateTime]::Now.Ticks)
            }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($e, $target, $true)
        }
    } finally {
        $zip.Dispose()
    }
}

# ------------------------------------------------------------------ Visual Studio extension
$vsInstalled = $false
if (-not $SkipVsix) {
    $instances = Get-VsInstances
    if ($instances.Count -eq 0) { throw 'No Visual Studio 2022 or 2026 installation found (vswhere).' }
    if (Test-VsRunning) {
        throw 'Visual Studio is running. Save your work, close Visual Studio and run this again - or run with -SkipVsix to set up Claude Code now and install the extension later.'
    }
    foreach ($vs in $instances) {
        Write-Step "Installing the extension into $($vs.displayName) ($($vs.installationVersion))"
        $installer = Join-Path $vs.installationPath 'Common7\IDE\VSIXInstaller.exe'
        $log = Join-Path $temp "vsix-$($vs.instanceId).log"
        Start-Process $installer -ArgumentList @('/quiet', "/instanceIds:$($vs.instanceId)", "/uninstall:$extensionId", "/logFile:$log") -Wait | Out-Null
        $code = (Start-Process $installer -ArgumentList @('/quiet', "/instanceIds:$($vs.instanceId)", $vsix, "/logFile:$log") -Wait -PassThru).ExitCode
        if ($code -ne 0) { throw "VSIXInstaller failed with exit code $code. Log: $log" }
        Write-Ok 'Installed.'
        $vsInstalled = $true
    }
}

# ------------------------------------------------------------------ bridge + skill
Write-Step 'Installing the MCP bridge'
try {
    Expand-FromVsix 'bridge/' $bridgeDir
    Write-Ok $bridgeExe
} catch {
    if (Test-Path $bridgeExe) { Write-Note "Bridge not updated ($($_.Exception.Message)); keeping the existing copy." }
    else { throw }
}

if (-not $SkipClaude) {
    Write-Step 'Installing the Claude skill'
    Expand-FromVsix 'skill/vs-debugger/' $skillDir
    Write-Ok (Join-Path $skillDir 'SKILL.md')

    Write-Step "Registering MCP server '$serverName' with Claude Code"
    if (Get-Command claude -ErrorAction SilentlyContinue) {
        Invoke-Claude "mcp remove --scope user $serverName" | Out-Null
        $r = Invoke-Claude "mcp add --scope user $serverName -- `"$bridgeExe`""
        if ($r.Code -ne 0) { throw "claude mcp add failed: $($r.Output)" }
        Write-Ok 'Registered for all projects (user scope).'
    } else {
        Write-Note "Claude Code CLI not found. After installing Claude Code run:"
        Write-Note "  claude mcp add --scope user $serverName -- `"$bridgeExe`""
        Write-Note "Other MCP clients: add a stdio server with command `"$bridgeExe`" (no arguments)."
    }
}

Remove-Item $temp -Recurse -Force -ErrorAction SilentlyContinue

Write-Host ''
Write-Host 'Done.' -ForegroundColor Green
if ($vsInstalled) { Write-Host '  * Start Visual Studio and open your project (the extension loads automatically).' }
elseif ($SkipVsix) { Write-Host '  * The Visual Studio extension was NOT installed (-SkipVsix). Close Visual Studio and run this again without -SkipVsix.' }
Write-Host '  * Start a NEW Claude Code session (or /mcp) and ask e.g. "set a breakpoint in main and step through it".'
Write-Host '  * In Visual Studio: Tools > MCP Debugger: Enabled (on/off), Tools > Options > MCP Debugger (settings).'
