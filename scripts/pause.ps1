#Requires -RunAsAdministrator
<#
  Pauses the ExitLock kill switch for a while (the tray's 暂停保护), or ends a pause now.

  pause.ps1 -Minutes N   Writes when the pause ends to pause-until.txt in the admin-only guard dir,
                         stops a running watchdog and removes the WFP filters. The watchdog tasks stay
                         registered: every run sees the pause and leaves the filters off until that
                         time, then puts them back (within a minute of it), whether or not the tray
                         is running, also after a restart.
  pause.ps1 -Resume      Ends the pause now: removes pause-until.txt and runs the watchdog once.
  pause.ps1 -Helpers     更新自愈任务: brings the helper scripts in the guard dir up to this version
                         (an app update does not touch them) and runs the watchdog once.
  pause.ps1 -VergeQuit Direct|Block
                         设置 → 退出 Clash Verge 后直接联网: Direct (the default) lets the watchdog take the
                         filters off while Clash Verge is quit; Block (strict-verge.txt) keeps them, so
                         nothing gets online without Clash Verge. Runs the watchdog once.

  Only an administrator can write the guard dir, so no other program can start or stretch a pause.
#>
param(
    [int]$Minutes = 0,
    [switch]$Resume,
    [switch]$Helpers,
    [ValidateSet('Direct', 'Block')]
    [string]$VergeQuit
)
$ErrorActionPreference = 'Stop'
$guard = 'C:\Program Files\ExitLock'
$pauseFile = Join-Path $guard 'pause-until.txt'
$quitFile = Join-Path $guard 'verge-closed.txt'     # the watchdog took the filters off: Clash Verge is quit
$strictFile = Join-Path $guard 'strict-verge.txt'
$log = Join-Path $guard 'pause.log'
function Log($m) {
    $ts = Get-Date -Format 'yyyy-MM-dd HH:mm:ss'
    try { "$ts $m" | Out-File $log -Append -Encoding utf8 } catch { }
    Write-Host $m
}
function Fail($m) {
    Log "FAIL: $m"
    exit 1
}

if (-not (Test-Path -LiteralPath (Join-Path $guard 'off.ps1'))) { Fail 'ExitLock is not deployed on this machine' }
if (Test-Path -LiteralPath (Join-Path $guard 'off.flag')) { Fail 'protection is turned off (off.flag): there is nothing to pause or resume' }
if (-not $Resume -and -not $Helpers -and -not $VergeQuit -and ($Minutes -lt 1 -or $Minutes -gt 1440)) { Fail ('minutes must be 1-1440, not ' + $Minutes) }

# The watchdog in the guard dir must know about pauses (an install before 0.7 has one that does
# not, and it would put the filters straight back): bring it and its wfp.cs up to this version, and
# the other helpers deploy copies there (the app's 更新自愈任务 compares the same six files).
$pairs = @(@('killswitch_watchdog.ps1', 'watchdog.ps1'), @('wfp.cs', 'wfp.cs'), @('killswitch_off.ps1', 'off.ps1'),
           @('acceptance.ps1', 'acceptance.ps1'), @('restore.ps1', 'restore.ps1'), @('corehost.ps1', 'corehost.ps1'))
foreach ($pair in $pairs) {
    $from = Join-Path $PSScriptRoot $pair[0]
    $to = Join-Path $guard $pair[1]
    if (-not (Test-Path -LiteralPath $from)) {
        if ($pair[0] -eq 'restore.ps1') { continue } # (deploy copies it only when it is there too)
        Fail ('missing next to this script: ' + $pair[0])
    }
    if (-not (Test-Path -LiteralPath $to) -or (Get-FileHash -LiteralPath $from).Hash -ne (Get-FileHash -LiteralPath $to).Hash) {
        Copy-Item -LiteralPath $from -Destination $to -Force
        Log ('updated ' + $to)
    }
}
# wfp.cs compiled once into the guard dir (wfp-<hash>.dll, corehost.ps1 Import-WfpGuard), so the
# watchdog runs that follow load it instead of compiling it each minute.
try {
    if (-not ('ExitLockWfp.Guard' -as [type])) {
        . (Join-Path $guard 'corehost.ps1')
        $how = Import-WfpGuard (Join-Path $guard 'wfp.cs') $guard
        if ($how -eq 'built') { Log ('wfp.cs compiled once to ' + (Split-Path -Leaf (Get-WfpDllPath (Join-Path $guard 'wfp.cs') $guard))) }
        elseif ($how -eq 'source') { Log 'WARN: wfp.cs could not be saved as a DLL; the watchdog compiles it each run' }
    }
} catch { Fail ('cannot compile wfp.cs: ' + $_) }

if ($Helpers) {
    Log 'helpers start'
    # One watchdog run with the new copies: it checks (and if need be rewrites) the filters.
    & "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File (Join-Path $guard 'watchdog.ps1')
    $s = [ExitLockWfp.Guard]::Read()
    Log ('WFP filters: ' + $s)
    if (-not $s.On -and -not (Test-Path -LiteralPath $pauseFile) -and -not (Test-Path -LiteralPath $quitFile)) { Fail 'the filters are not in place after the watchdog run; it tries again every minute (see watchdog.log)' }
    Log 'helpers OK: the helper scripts are up to date'
    exit 0
}

if ($VergeQuit) {
    Log ('verge-quit start: ' + $VergeQuit)
    if ($VergeQuit -eq 'Block') { [System.IO.File]::WriteAllText($strictFile, 'Clash Verge quit: keep the network cut', (New-Object System.Text.UTF8Encoding($false))) }
    else { Remove-Item -LiteralPath $strictFile -Force -ErrorAction SilentlyContinue }
    if ((Test-Path -LiteralPath $strictFile) -ne ($VergeQuit -eq 'Block')) { Fail 'could not change strict-verge.txt' }
    # One watchdog run: with Block and Clash Verge quit, it puts the filters back now.
    & "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File (Join-Path $guard 'watchdog.ps1')
    $s = [ExitLockWfp.Guard]::Read()
    Log ('WFP filters: ' + $s)
    if ($VergeQuit -eq 'Block' -and -not $s.On -and -not (Test-Path -LiteralPath $pauseFile)) { Fail 'the filters are not back; the watchdog tries again every minute (see watchdog.log)' }
    Log ('verge-quit OK: ' + $(if ($VergeQuit -eq 'Block') { 'the network stays cut while Clash Verge is quit' } else { 'direct access while Clash Verge is quit' }))
    exit 0
}

if ($Resume) {
    Log 'resume start'
    Remove-Item -LiteralPath $pauseFile -Force -ErrorAction SilentlyContinue
    if (Test-Path -LiteralPath $pauseFile) { Fail 'could not remove pause-until.txt' }
    # The watchdog puts the filters back (the same code the tasks run every minute).
    & "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File (Join-Path $guard 'watchdog.ps1')
    $s = [ExitLockWfp.Guard]::Read()
    Log ('WFP filters: ' + $s)
    if (-not $s.On -and (Test-Path -LiteralPath $quitFile)) {
        Log 'resume OK: Clash Verge is quit, so the network stays direct; protection comes back when it runs again'
        exit 0
    }
    if (-not $s.On) { Fail 'the filters are not back; the watchdog tries again every minute (see watchdog.log)' }
    Log 'resume OK: protection is on again'
    exit 0
}

$until = [datetime]::UtcNow.AddMinutes($Minutes)
Log ('pause start: ' + $Minutes + ' min, until ' + $until.ToLocalTime().ToString('yyyy-MM-dd HH:mm:ss'))
# 1. The end time first: a watchdog that starts from now on sees it and leaves the filters alone.
[System.IO.File]::WriteAllText($pauseFile, $until.ToString('o'), (New-Object System.Text.UTF8Encoding($false)))
# 2. One that is running already may be about to put filters back: stop it.
Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" -ErrorAction SilentlyContinue |
    Where-Object { $_.CommandLine -match 'ExitLock\\watchdog\.ps1' } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
# 3. Remove the filters (all or none, in one transaction).
try {
    $n = [ExitLockWfp.Guard]::Remove()
    $s = [ExitLockWfp.Guard]::Read()
    Log ('WFP filters removed: ' + $n + '; now ' + $s)
    if (-not $s.Known -or $s.SubLayer -or $s.Filters -gt 0 -or $s.BootFilters -gt 0) { throw ('still there: ' + $s) }
} catch {
    # Not paused after all: drop the end time, so the watchdog keeps (or puts back) the filters.
    Remove-Item -LiteralPath $pauseFile -Force -ErrorAction SilentlyContinue
    Fail ('WFP filters: ' + $_)
}
Log ('pause OK: protection comes back at ' + $until.ToLocalTime().ToString('HH:mm') + ' (the watchdog runs every minute)')
exit 0
