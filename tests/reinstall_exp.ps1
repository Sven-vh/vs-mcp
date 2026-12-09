# Dev loop: close the experimental VS instance (only the one started with /rootSuffix Exp),
# rebuild, reinstall into Exp and relaunch it on the example folder.
param([string]$Open = (Join-Path $PSScriptRoot '..\example'), [switch]$NoLaunch)

$ErrorActionPreference = 'Stop'
$exp = Get-CimInstance Win32_Process -Filter "Name='devenv.exe'" | Where-Object { $_.CommandLine -match '(?i)rootsuffix\s+Exp' }
foreach ($p in $exp) {
    $proc = Get-Process -Id $p.ProcessId -ErrorAction SilentlyContinue
    if ($proc) {
        Write-Host "Closing Exp instance pid $($p.ProcessId)..." -ForegroundColor Cyan
        [void]$proc.CloseMainWindow()
        if (-not $proc.WaitForExit(30000)) { Write-Warning 'Exp did not close; killing it.'; $proc.Kill(); $proc.WaitForExit() }
    }
}

& (Join-Path $PSScriptRoot '..\build.ps1') -Configuration Debug -InstallExp | Where-Object { $_ -notmatch 'warning (VSTHRD|VSSDK)' }
if (-not $NoLaunch) {
    # Discovery files of killed instances linger (the bridge skips them); clear them so the wait below is accurate.
    Get-ChildItem (Join-Path $env:LOCALAPPDATA 'VsMcpDebugger\instances') -Filter *.json -ErrorAction SilentlyContinue |
        Where-Object { -not (Get-Process -Id ([int]$_.BaseName) -ErrorAction SilentlyContinue) } | Remove-Item -ErrorAction SilentlyContinue
    $vsRoot = & (Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe') -latest -products * -version '[17.0,18.0)' -property installationPath
    Start-Process (Join-Path $vsRoot 'Common7\IDE\devenv.exe') -ArgumentList @('/rootSuffix', 'Exp', $Open)
    $dir = Join-Path $env:LOCALAPPDATA 'VsMcpDebugger\instances'
    for ($i = 0; $i -lt 90; $i++) {
        $new = Get-ChildItem $dir -Filter *.json -ErrorAction SilentlyContinue | Where-Object { (Get-Content $_.FullName -Raw) -match '"rootSuffix": "Exp"' }
        if ($new) { break }
        Start-Sleep 1
    }
    Write-Host "Exp instance ready: $($new.Name)" -ForegroundColor Green
}
