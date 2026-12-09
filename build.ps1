# Build the MCP Debugger: the stdio bridge (VsMcpBridge.exe) and the VS extension (.vsix, which
# bundles the bridge and the Claude skill).
#
#   .\build.ps1                          Release build -> dist\VsMcpDebugger.vsix
#   .\build.ps1 -Version 0.2.7           stamp a version first (CI does this; edits the version files)
#   .\build.ps1 -Configuration Debug -InstallExp [-Launch]   dev loop with the experimental instance
#
# Needs Visual Studio 2022 (any edition, or Build Tools) with MSBuild, and the .NET SDK. The
# "Visual Studio extension development" workload is NOT needed: the VSSDK build tools come from NuGet.

[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$Version,
    [switch]$InstallExp,
    [switch]$Launch,
    [string]$LaunchArgs = ''
)

$ErrorActionPreference = 'Stop'
$root        = $PSScriptRoot
$bridgeProj  = Join-Path $root 'src\VsMcpBridge\VsMcpBridge.csproj'
$extDir      = Join-Path $root 'src\VsMcpDebugger'
$extProj     = Join-Path $extDir 'VsMcpDebugger.csproj'
$bridgeOut   = Join-Path $root 'artifacts\bridge'
$dist        = Join-Path $root 'dist'
$extensionId = 'VsMcpDebugger.5E3A9C21-7B4D-4F8E-A1C6-2D9B8E7F4A10'
$isCi        = [bool]$env:CI

# ------------------------------------------------------------------ locate Visual Studio
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path $vswhere)) { throw 'vswhere.exe not found: install Visual Studio 2022 or the VS 2022 Build Tools.' }
$msbuild = & $vswhere -latest -products * -version '[17.0,)' -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
if (-not $msbuild) { throw 'MSBuild not found (vswhere).' }
$vsRoot = & $vswhere -latest -products * -version '[17.0,19.0)' -property installationPath | Select-Object -First 1
Write-Host "MSBuild: $msbuild"

# ------------------------------------------------------------------ version stamp
if ($Version) {
    if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Version must look like 1.2.3, got '$Version'." }
    Write-Host "Stamping version $Version" -ForegroundColor Cyan
    $manifest = Join-Path $extDir 'source.extension.vsixmanifest'
    (Get-Content $manifest -Raw) -replace '(<Identity\b[^>]*\bVersion=")[^"]+(")', "`${1}$Version`${2}" | Set-Content $manifest -NoNewline -Encoding utf8
    $asm = Join-Path $extDir 'Properties\AssemblyInfo.cs'
    (Get-Content $asm -Raw) -replace '(Assembly(File)?Version\(")[^"]+("\))', "`${1}$Version.0`${3}" | Set-Content $asm -NoNewline -Encoding utf8
    $ids = Join-Path $extDir 'PackageIds.cs'
    (Get-Content $ids -Raw) -replace '(public const string Version = ")[^"]+(";)', "`${1}$Version`${2}" | Set-Content $ids -NoNewline -Encoding utf8
}
$bridgeVersionArgs = if ($Version) { @("-p:Version=$Version", "-p:FileVersion=$Version.0", "-p:AssemblyVersion=$Version.0") } else { @() }

# ------------------------------------------------------------------ build
Write-Host '== Bridge ==' -ForegroundColor Cyan
& dotnet build $bridgeProj -c Release -o $bridgeOut -nologo -v:minimal @bridgeVersionArgs
if ($LASTEXITCODE -ne 0) { throw "Bridge build failed ($LASTEXITCODE)." }
Remove-Item (Join-Path $bridgeOut '*.pdb') -ErrorAction SilentlyContinue

Write-Host '== Extension ==' -ForegroundColor Cyan
& $msbuild $extProj -t:restore -v:minimal -nologo
if ($LASTEXITCODE -ne 0) { throw "Restore failed ($LASTEXITCODE)." }
& $msbuild $extProj -t:Rebuild "-p:Configuration=$Configuration" -v:minimal -nologo
if ($LASTEXITCODE -ne 0) { throw "Extension build failed ($LASTEXITCODE)." }

$vsix = Join-Path $extDir "bin\$Configuration\VsMcpDebugger.vsix"
if (-not (Test-Path $vsix)) { throw "No .vsix produced at $vsix" }

# Sanity check: the VSIX must carry the bridge and the skill, or "install and go" breaks.
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::OpenRead($vsix)
$entries = $zip.Entries | ForEach-Object FullName
$zip.Dispose()
foreach ($required in 'bridge/VsMcpBridge.exe', 'skill/vs-debugger/SKILL.md', 'VsMcpDebugger.dll') {
    if ($entries -notcontains $required) { throw "VSIX is missing $required" }
}

New-Item -ItemType Directory -Force -Path (Join-Path $dist 'bridge') | Out-Null
Copy-Item $vsix (Join-Path $dist 'VsMcpDebugger.vsix') -Force
Copy-Item (Join-Path $bridgeOut '*') (Join-Path $dist 'bridge') -Force
Copy-Item (Join-Path $root 'scripts\Install-VsMcpDebugger.ps1') $dist -Force
Write-Host "Built: $dist\VsMcpDebugger.vsix" -ForegroundColor Green

# Keep a local dev machine's stable bridge in sync (the extension also does this on startup).
if (-not $isCi) {
    $stableBridge = Join-Path $env:LOCALAPPDATA 'VsMcpDebugger\bridge'
    try {
        New-Item -ItemType Directory -Force -Path $stableBridge | Out-Null
        Copy-Item (Join-Path $bridgeOut '*') $stableBridge -Force
    } catch {
        Write-Warning "Could not update $stableBridge (an agent session is probably running the bridge): $($_.Exception.Message)"
    }
}

# ------------------------------------------------------------------ dev: experimental instance
if ($InstallExp -or $Launch) {
    if (-not $vsRoot) { throw 'Visual Studio 2022/2026 IDE not found.' }
    $devenv = Join-Path $vsRoot 'Common7\IDE\devenv.exe'
    $vsixInstaller = Join-Path $vsRoot 'Common7\IDE\VSIXInstaller.exe'
}

if ($InstallExp) {
    Write-Host '== Installing into the experimental instance (Exp) ==' -ForegroundColor Cyan
    $log = Join-Path $env:TEMP 'vsmcpdebugger_vsix.log'
    Start-Process -FilePath $vsixInstaller -ArgumentList @('/quiet', '/rootSuffix:Exp', "/uninstall:$extensionId", "/logFile:$log") -Wait | Out-Null
    $code = (Start-Process -FilePath $vsixInstaller -ArgumentList @('/quiet', '/rootSuffix:Exp', (Join-Path $dist 'VsMcpDebugger.vsix'), "/logFile:$log") -Wait -PassThru).ExitCode
    if ($code -ne 0) { throw "Install failed ($code). Log: $log (close the Exp instance first)" }
    # Every install lands in a new random folder; re-merge pkgdefs or VS loads the old path.
    Start-Process $devenv -ArgumentList @('/rootSuffix', 'Exp', '/updateconfiguration') -Wait | Out-Null
    Write-Host 'Installed into Exp.' -ForegroundColor Green
}

if ($Launch) {
    $argList = @('/rootSuffix', 'Exp')
    if ($LaunchArgs) { $argList += $LaunchArgs }
    Start-Process -FilePath $devenv -ArgumentList $argList
}
