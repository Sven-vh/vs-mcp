# Run the asserting scenarios against one VS instance with a given bridge.
#   .\tests\run_all.ps1 -VsPid 1234 [-Bridge ..\artifacts\bridge\VsMcpBridge.exe] [-Out $env:TEMP\vsmcp_tests]
param([Parameter(Mandatory)][int]$VsPid, [string]$Bridge = (Join-Path $PSScriptRoot '..\artifacts\bridge\VsMcpBridge.exe'),
      [string]$Out = (Join-Path $env:TEMP 'vsmcp_tests'), [string[]]$Scenarios = @('fast', 'set_next', 'threads', 'bp_memory', 'polish'))
$env:VSMCP_PID = "$VsPid"
$env:VSMCP_BRIDGE = (Resolve-Path $Bridge).Path
New-Item -ItemType Directory -Force -Path $Out | Out-Null
Push-Location $PSScriptRoot
try {
    # Close a leftover VS prompt (e.g. the Exp hive's first-run account dialog). PowerShell 5.1 strips
    # quotes from native arguments, so no JSON on the command line.
    python -c "from mcp_call import Client; c = Client(); c.call('debuggee_dialog', {'target': 'vs', 'action': 'close'}); c.close()" | Out-Null
    $failed = 0
    foreach ($s in $Scenarios) {
        $log = Join-Path $Out "$s.txt"
        python "scenario_$s.py" *> $log
        $code = $LASTEXITCODE
        if ($code -ne 0) { $failed++ }
        Write-Host ("{0,-10} {1}" -f $s, $(if ($code -eq 0) { 'PASS' } else { 'FAIL' }))
        if ($code -ne 0) { Get-Content $log | Select-String -Pattern '^  ' -Context 0 | Select-Object -Last 15 | ForEach-Object { Write-Host "   $($_.Line)" } }
    }
    Write-Host "logs: $Out"
    exit $failed
} finally { Pop-Location }
