# Dev helper: run the CI build (version stamp + Release) in a throw-away copy of the repo and
# verify the artifacts, without touching the working tree.
param([string]$Version = '0.2.999')
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot
$t = Join-Path $env:TEMP 'vsmcp_ci_check'
if (Test-Path $t) { Remove-Item $t -Recurse -Force }
robocopy $repo $t /E /XD bin obj out .vs artifacts dist .git __pycache__ docs /NFL /NDL /NJH /NJS | Out-Null

$env:CI = 'true'
try {
    & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $t 'build.ps1') -Configuration Release -Version $Version 2>&1 |
        Select-String 'Stamping|error|Built|MSBuild:'
    if ($LASTEXITCODE -ne 0) { throw "build failed ($LASTEXITCODE)" }
} finally {
    Remove-Item Env:\CI
}

'--- stamped sources'
Select-String -Path "$t\src\VsMcpDebugger\source.extension.vsixmanifest", "$t\src\VsMcpDebugger\Properties\AssemblyInfo.cs", "$t\src\VsMcpDebugger\PackageIds.cs" -Pattern ([regex]::Escape($Version)) |
    ForEach-Object { "$($_.Filename): $($_.Line.Trim())" }
'--- bridge file version: ' + (Get-Item "$t\dist\bridge\VsMcpBridge.exe").VersionInfo.FileVersion
'--- vsix'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$z = [IO.Compression.ZipFile]::OpenRead("$t\dist\VsMcpDebugger.vsix")
$z.Entries | ForEach-Object { "  $($_.FullName)  $($_.Length)" }
$r = New-Object IO.StreamReader($z.GetEntry('extension.vsixmanifest').Open())
($r.ReadToEnd() -split "`n" | Select-String '<Identity').Line.Trim()
$r.Close(); $z.Dispose()
'--- dist: ' + ((Get-ChildItem "$t\dist" | ForEach-Object Name) -join ', ')
