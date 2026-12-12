<#
  ExitLock watchdog: runs as SYSTEM at startup, every minute (task ExitLock) and every
  5 minutes (task ExitLockRepair). Puts the WFP filters back in one transaction when any is
  missing, disabled or different from what this machine needs (a new Clash core path, a TUN
  address that changed, the programs in direct-apps.txt), takes them off while Clash Verge is
  quit (unless strict-verge.txt says not to), starts Clash Verge's service when it stays
  stopped, and re-registers its own tasks.
#>
param(
    [string]$ClashVergeDir = 'C:\Program Files\Clash Verge'
)
$ErrorActionPreference = 'Stop'
function Find-ExeDir([string]$exe, [string[]]$candidates) {
    $n = [IO.Path]::GetFileNameWithoutExtension($exe)
    $p = Get-Process -Name $n -ErrorAction SilentlyContinue | Where-Object { $_.Path } | Select-Object -First 1
    if ($p) { return (Split-Path -Parent $p.Path) }
    foreach ($c in $candidates) { if (Test-Path -LiteralPath (Join-Path $c $exe)) { return $c } }
    return ''
}
if (-not (Test-Path -LiteralPath (Join-Path $ClashVergeDir 'clash-verge.exe'))) {
    $d = Find-ExeDir 'clash-verge.exe' @(
        (Join-Path $env:ProgramFiles 'Clash Verge'),
        (Join-Path $env:LOCALAPPDATA 'Programs\Clash Verge'),
        'D:\Clash Verge'
    )
    if ($d) { $ClashVergeDir = $d }
}
$guard = 'C:\Program Files\ExitLock'
$flag = Join-Path $guard 'off.flag'
$log = Join-Path $guard 'watchdog.log'
# Clash Verge's TUN adapter is named Meta unless renamed in its settings (tun.device in its
# config); its wintun description says Meta or Mihomo either way. Read-TunDevice gives the
# configured name ('' when none); Get-TunName the adapter, one that is up first ('Meta' when
# there is none, so checks and messages read as before).
function Read-TunDevice([string]$Config) {
    # ExitLock's own core or another client's (corehost.ps1): the adapter it uses.
    if ($script:coreHost -and $script:coreHost.tun) { return [string]$script:coreHost.tun }
    if (-not $Config -or -not (Test-Path -LiteralPath $Config)) { return '' }
    try {
        $t = [IO.File]::ReadAllText($Config)
        $m = [regex]::Match($t, '(?m)^tun:[ \t]*\r?\n(?:[ \t]+.*\r?\n|[ \t]*\r?\n)*?[ \t]+device:[ \t]*["'']?([^"''\r\n#]*?)["'']?[ \t]*(?:#.*)?\r?$')
        if ($m.Success) { return $m.Groups[1].Value.Trim() }
    } catch { }
    return ''
}
function Get-TunName([string]$Config) {
    $want = Read-TunDevice $Config
    $seen = ''
    foreach ($n in [Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces()) {
        $d = [string]$n.Description
        if (-not (($want -and $n.Name -eq $want) -or $n.Name -eq 'Meta' -or $d -like 'Meta Tunnel*' -or $d -like 'Mihomo*')) { continue }
        if ([string]$n.OperationalStatus -eq 'Up') { return $n.Name }
        if (-not $seen) { $seen = $n.Name }
    }
    if ($seen) { return $seen }
    if ($want) { return $want }
    return 'Meta'
}
# (SYSTEM has no user config to read: the adapter's name and description decide)
$tunCfg = ''
# ExitLock's own core or another client's (core-host.txt, read by corehost.ps1 next to this
# script); $null: Clash Verge, as before.
$coreHost = $null
$hostScript = Join-Path $PSScriptRoot 'corehost.ps1'
if (Test-Path -LiteralPath $hostScript) { . $hostScript; $coreHost = Read-CoreHost }
function Log($m) {
    $ts = Get-Date -Format 'yyyy-MM-dd HH:mm:ss'
    $line = "$ts $m"
    # Two tasks can overlap; serialize appends with a named mutex.
    $mtx = $null
    try {
        $mtx = New-Object System.Threading.Mutex($false, 'ExitLockLogMutex')
        if ($mtx.WaitOne(10000)) {
            # Two or three lines a minute: past 1 MB the log moves to watchdog.log.old (replacing the
            # previous one), so the two stay under 2 MB. Readers only look at the last lines.
            $fi = New-Object System.IO.FileInfo($log)
            if ($fi.Exists -and $fi.Length -gt 1MB) {
                [System.IO.File]::Copy($log, $log + '.old', $true)
                [System.IO.File]::WriteAllText($log, '', (New-Object System.Text.UTF8Encoding($false)))
            }
            [System.IO.File]::AppendAllText($log, $line + [Environment]::NewLine, (New-Object System.Text.UTF8Encoding($false)))
        }
    } catch { } finally {
        if ($mtx) {
            try { $mtx.ReleaseMutex() } catch { }
            $mtx.Dispose()
        }
    }
}
function Stop-IfOff {
    if (Test-Path -LiteralPath $flag) { Log 'off.flag present; exit'; exit 0 }
}
# 暂停保护: pause.ps1 wrote when the pause ends (UTC, round-trip format). Until then every run
# leaves the filters off. Once that time has passed, or the file makes no sense, or it says more
# than a day ahead, the file goes and the filters are put back below.
$pauseFile = Join-Path $guard 'pause-until.txt'
$script:pauseOver = $false
function Stop-IfPaused {
    if (-not (Test-Path -LiteralPath $pauseFile)) { return }
    $until = $null
    try {
        $text = ([System.IO.File]::ReadAllText($pauseFile)).Trim()
        $until = [datetime]::Parse($text, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind).ToUniversalTime()
    } catch { $until = $null }
    $now = [datetime]::UtcNow
    if ($until -and $until -gt $now -and $until -le $now.AddHours(24)) {
        Log ('paused until ' + $until.ToLocalTime().ToString('yyyy-MM-dd HH:mm:ss') + '; filters left off')
        exit 0
    }
    Remove-Item -LiteralPath $pauseFile -Force -ErrorAction SilentlyContinue
    Log ('pause over' + $(if ($until) { ' (it was until ' + $until.ToLocalTime().ToString('yyyy-MM-dd HH:mm:ss') + ')' } else { ' (pause-until.txt unreadable)' }))
    $script:pauseOver = $true
}
# Clash Verge's service runs the core that holds the TUN. Stopped (it failed at boot, or crashed),
# nothing gets online even with Clash Verge open, so it is started again once it has been stopped
# for 90 s. Not when it is disabled, or manual with Clash Verge closed (Clash Verge starts it then),
# nor while a Clash Verge setup or the service's (un)installer runs, nor while the disruptive
# acceptance has it stopped. Returns clear (not stopped, or not ours to start: forget when it
# stopped), note (first seen stopped), wait, setup, test or start.
function Get-ServiceStep([string]$Status, [string]$StartType, [bool]$VergeUp, $Since, [datetime]$Now, [string[]]$Setup, [bool]$Testing) {
    if ($Status -ne 'Stopped' -or $StartType -eq 'Disabled' -or ($StartType -ne 'Automatic' -and -not $VergeUp)) { return 'clear' }
    if (-not $Since -or $Since -gt $Now) { return 'note' }
    if (($Now - $Since).TotalSeconds -lt 90) { return 'wait' }
    if ($Setup.Count -gt 0) { return 'setup' }
    if ($Testing) { return 'test' }
    return 'start'
}
# ExitLock's own core (run by its task) stopped: nothing else starts it again (the task's restart
# on failure covers a start that fails, not a core that ends later), so it is started at once,
# except while core_install.ps1 or deploy.ps1 runs (they stop it to restart, update or remove it).
# Returns clear (running), setup (one of them runs) or start.
function Get-CoreTaskStep([string]$Status, [bool]$Installing) {
    if ($Status -ne 'Stopped') { return 'clear' }
    if ($Installing) { return 'setup' }
    return 'start'
}
# core_install.ps1 or deploy.ps1 running (see Get-CoreTaskStep).
function Test-CoreInstalling {
    return [bool](Get-CimInstance Win32_Process -Filter "Name='powershell.exe' OR Name='pwsh.exe'" -ErrorAction SilentlyContinue |
        Where-Object { [string]$_.CommandLine -match '(core_install|deploy)\.ps1' })
}
# ExitLock's own core running without its TUN (it gave up creating the adapter, at startup
# say: it keeps running, with only its proxy port). Started again once that has lasted 50 s (two
# runs agree), then after 2, 4, 8, 16 and from then on 30 minutes. $Since: when first seen
# (UTC), $Tries: starts so far, $Last: the last start (UTC). Returns note, wait or start.
function Get-NoTunStep($Since, [int]$Tries, $Last, [datetime]$Now) {
    if (-not $Since -or $Since -gt $Now) { return 'note' }
    if (($Now - $Since).TotalSeconds -lt 50) { return 'wait' }
    if ($Tries -gt 0 -and $Last -and $Last -le $Now -and ($Now - $Last).TotalMinutes -lt [Math]::Min(30, [Math]::Pow(2, $Tries))) { return 'wait' }
    return 'start'
}
function ConvertTo-Utc([string]$Text) {
    if (-not $Text) { return $null }
    try { return [datetime]::Parse($Text, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind).ToUniversalTime() }
    catch { return $null }
}
# Step 2b: the built-in core runs; its TUN is checked and, per Get-NoTunStep, the core started again.
function Repair-BuiltinTun([string]$StateFile) {
    $tunName = if ($coreHost.tun) { [string]$coreHost.tun } else { $BuiltinTun }
    $label = $coreHost.name + ' core'
    if (Get-NetAdapter -Name $tunName -ErrorAction SilentlyContinue | Where-Object { [string]$_.Status -eq 'Up' }) {
        if (Test-Path -LiteralPath $StateFile) {
            Remove-Item -LiteralPath $StateFile -Force -ErrorAction SilentlyContinue
            Log ($label + ': its TUN ' + $tunName + ' is up again')
        }
        return
    }
    $boot = ''
    try { $boot = ([datetime](Get-CimInstance Win32_OperatingSystem -ErrorAction Stop).LastBootUpTime).ToUniversalTime().ToString('o') } catch { }
    $st = @{}
    if (Test-Path -LiteralPath $StateFile) {
        try {
            foreach ($line in [IO.File]::ReadAllLines($StateFile)) { $i = $line.IndexOf('='); if ($i -gt 0) { $st[$line.Substring(0, $i)] = $line.Substring($i + 1) } }
        } catch { $st = @{} }
        if ($boot -and $st['boot'] -ne $boot) { $st = @{} } # left from a boot before
    }
    $save = { [IO.File]::WriteAllLines($StateFile, [string[]]@($st.Keys | ForEach-Object { $_ + '=' + $st[$_] })) }
    $now = [datetime]::UtcNow
    $tries = 0
    [void][int]::TryParse([string]$st['tries'], [ref]$tries)
    $since = ConvertTo-Utc $st['since']
    $step = Get-NoTunStep $since $tries (ConvertTo-Utc $st['last']) $now
    if ($step -eq 'note') {
        $st = @{ since = $now.ToString('o'); tries = '0'; boot = $boot }
        & $save
        Log ($label + ' runs without its TUN ' + $tunName + '; starting it again if that lasts')
        return
    }
    if ($step -ne 'start') { return }
    # One start at a time: both watchdog tasks may run this minute.
    $mutex = Enter-CoreStart
    if (-not $mutex) { return }
    try {
        $tries++
        $st['tries'] = [string]$tries
        $st['last'] = $now.ToString('o')
        & $save
        $up = Restart-BuiltinCore $tunName
        $what = $label + ' ran without its TUN since ' + $since.ToLocalTime().ToString('HH:mm:ss') + '; started it again (' + $tries + ')'
        if ($up) {
            Remove-Item -LiteralPath $StateFile -Force -ErrorAction SilentlyContinue
            Log ($what + ': TUN up')
            return
        }
        Log ($what + ': still no TUN')
        if (-not $st['said']) {
            $r = Get-BuiltinCoreSays 8
            if ($r.Up) { Log '  run by the watchdog, the core brought its TUN up (only its start from the task failed)' }
            elseif ($r.Exited) { Log '  run by the watchdog, the core quit by itself' }
            $lines = @($r.Lines)
            if ($lines.Count -eq 0) { Log '  core: no error in its output' }
            foreach ($l in $lines) { Log ('  core: ' + $l) }
            $st['said'] = '1'
            & $save
            Start-ScheduledTask -TaskName $coreHost.task -ErrorAction SilentlyContinue
        }
    } catch {
        Log ($label + ' without its TUN; could not start it again: ' + $_.Exception.Message)
    } finally {
        $mutex.ReleaseMutex()
        $mutex.Dispose()
    }
}
# A machine-wide mutex that SYSTEM (the tasks) and an administrator (pause.ps1 runs this script)
# can both open, whichever made it: one SYSTEM makes gets a DACL that lets administrators only
# wait on it. $null when it cannot be had.
function New-SharedMutex([string]$Name) {
    try {
        $sec = New-Object System.Security.AccessControl.MutexSecurity
        foreach ($sid in 'S-1-5-18', 'S-1-5-32-544') {
            $sec.AddAccessRule((New-Object System.Security.AccessControl.MutexAccessRule(
                (New-Object System.Security.Principal.SecurityIdentifier $sid), 'FullControl', 'Allow')))
        }
        $made = $false
        return (New-Object System.Threading.Mutex($false, $Name, [ref]$made, $sec))
    } catch { return $null }
}
# The mutex for starting the built-in core (both watchdog tasks may run this minute), or $null
# when the other run holds it. The caller releases and disposes it.
function Enter-CoreStart {
    $mutex = New-SharedMutex 'Global\ExitLockCoreStart'
    if (-not $mutex) { return $null }
    $owned = $false
    try { $owned = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $owned = $true }
    if (-not $owned) { $mutex.Dispose(); return $null }
    return $mutex
}
# The built-in core started again from its task; $true when its TUN is up within 30 seconds.
function Restart-BuiltinCore([string]$TunName) {
    try { Stop-ScheduledTask -TaskName $coreHost.task -ErrorAction SilentlyContinue } catch { }
    Get-Process -Name $coreHost.coreproc -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    for ($i = 0; $i -lt 20 -and (Get-Process -Name $coreHost.coreproc -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 250 }
    Start-ScheduledTask -TaskName $coreHost.task -ErrorAction Stop
    $up = $false
    for ($i = 0; $i -lt 60 -and -not $up; $i++) {
        Start-Sleep -Milliseconds 500
        $up = [bool](Get-NetAdapter -Name $TunName -ErrorAction SilentlyContinue | Where-Object { [string]$_.Status -eq 'Up' })
    }
    return $up
}
# 退出 Clash Verge 后放行直连 (on unless strict-verge.txt is in the guard dir). Clash Verge quit on
# purpose leaves neither its window nor its core running (it has the service stop the core), and
# then the filters come off until either runs again: the PC goes online directly without turning
# protection off and on. Everything else keeps them, failing closed:
#   running   the window, a core or the TUN is there (a core gone with the window open is a crash,
#             a dead node or TUN turned off: exactly what the filters are for)
#   strict    the user wants the network cut whenever Clash Verge is closed
#   unknown   a process or adapter list failed
#   setup     a Clash Verge setup or service (un)installer runs (an update closes it for a while)
#   nologon   nobody is signed in (at boot, before Clash Verge can start)
#   uninstalled  clash-verge.exe is gone from where it was seen ($Installed false): not a quit
#   starting  signed in less than 2 minutes ago: Clash Verge may still be starting
#   notseen   it has not run since this sign-in ($Seen false: a slow start, or no start at login):
#             not a quit either
#   note      first seen gone: noted, the filters stay
#   wait      gone for less than 50 s (so at least two runs a minute apart agree)
#   open      take the filters off, or leave them off ($Open: they are off already for this, and
#             stay off without waiting again, as long as someone is signed in)
# $Gui and $Core are $true, $false or $null (unknown); $GoneSince and $LogonAt UTC or $null.
function Get-VergeStep([bool]$Strict, $Gui, $Core, $GoneSince, $LogonAt, [datetime]$Now, [string[]]$Setup, [bool]$Open, [bool]$Seen = $true, [bool]$Installed = $true) {
    if ($Strict) { return 'strict' }
    if ($null -eq $Gui -or $null -eq $Core) { return 'unknown' }
    if ($Gui -or $Core) { return 'running' }
    if ($Setup.Count -gt 0) { return 'setup' }
    if (-not $LogonAt) { return 'nologon' }
    if (-not $Installed) { return 'uninstalled' }
    if ($Open) { return 'open' }
    if ($LogonAt -gt $Now -or ($Now - $LogonAt).TotalSeconds -lt 120) { return 'starting' }
    if (-not $Seen) { return 'notseen' }
    if (-not $GoneSince -or $GoneSince -gt $Now) { return 'note' }
    if (($Now - $GoneSince).TotalSeconds -lt 50) { return 'wait' }
    return 'open'
}
# key=value lines (verge-seen.txt) as a hashtable, and back.
function Read-KeyFile([string]$Path) {
    $h = @{}
    if (Test-Path -LiteralPath $Path) {
        try {
            foreach ($line in [IO.File]::ReadAllLines($Path, [Text.Encoding]::UTF8)) { $i = $line.IndexOf('='); if ($i -gt 0) { $h[$line.Substring(0, $i)] = $line.Substring($i + 1) } }
        } catch { $h = @{} }
    }
    return $h
}
function Write-KeyFile([string]$Path, $H) {
    try { [IO.File]::WriteAllLines($Path, [string[]]@($H.Keys | Sort-Object | ForEach-Object { $_ + '=' + $H[$_] }), (New-Object Text.UTF8Encoding($false))) } catch { }
}
# Whether Clash Verge ran in this sign-in (Get-VergeStep's $Seen), kept in verge-seen.txt: logon
# (the sign-in it is about: the oldest Explorer's start, UTC), seen (1 once Clash Verge or its core
# ran in it), said (1 once 'has not started' is logged) and exe (where clash-verge.exe last ran,
# kept across sign-ins, so an uninstall can be told from a quit). $St is changed in place; returns
# $true when it changed.
function Update-VergeSeen($St, [string]$Logon, [bool]$Running, [string]$Exe) {
    $changed = $false
    if ($Logon -and $St['logon'] -ne $Logon) { $St['logon'] = $Logon; $St['seen'] = ''; $St['said'] = ''; $changed = $true }
    if ($Logon -and $Running -and $St['seen'] -ne '1') { $St['seen'] = '1'; $changed = $true }
    if ($Exe -and $St['exe'] -ne $Exe) { $St['exe'] = $Exe; $changed = $true }
    return $changed
}
# Whether Clash Verge (or the client core-host.txt names) is still installed (Get-VergeStep's
# $Installed). $false only when its program was seen at a known path and neither that path nor
# any usual install folder (also each user's own) has it any more: a folder never seen counts.
function Test-VergeInstalled([string]$Exe) {
    if ($coreHost) { return ((-not $coreHost.gui) -or (Test-Path -LiteralPath $coreHost.gui)) }
    if (-not $Exe -or (Test-Path -LiteralPath $Exe)) { return $true }
    $dirs = @($ClashVergeDir, (Join-Path $env:ProgramFiles 'Clash Verge'), 'D:\Clash Verge')
    try { $dirs += @(Get-ChildItem -LiteralPath (Join-Path $env:SystemDrive 'Users') -Directory -ErrorAction Stop | ForEach-Object { Join-Path $_.FullName 'AppData\Local\Programs\Clash Verge' }) }
    catch { return $true }
    foreach ($d in $dirs) { if ($d -and (Test-Path -LiteralPath (Join-Path $d 'clash-verge.exe'))) { return $true } }
    return $false
}
# 2a's backoff: stopping Clash Verge's core and starting the chosen core again is done at most
# twice within 10 minutes; after that the next time waits until 15 minutes after the last.
# $Restarts: when it was done (UTC). Returns restart or wait.
function Get-ConflictStep([datetime[]]$Restarts, [datetime]$Now) {
    $r = @($Restarts | Where-Object { $_ -le $Now } | Sort-Object)
    if ($r.Count -lt 2) { return 'restart' }
    $last = $r[$r.Count - 1]
    if (($last - $r[$r.Count - 2]).TotalMinutes -le 10 -and ($Now - $last).TotalMinutes -lt 15) { return 'wait' }
    return 'restart'
}
# Whether 2a may stop Clash Verge's core now (Get-ConflictStep); a restart is recorded. The times
# are kept in verge-core-conflict.txt (UTC, one per line, the last 2 hours), rewritten on every
# run that finds the clash, so the app warns while the file is recent.
function Test-ConflictRestart {
    $file = Join-Path $guard 'verge-core-conflict.txt'
    $now = [datetime]::UtcNow
    $times = @()
    if (Test-Path -LiteralPath $file) {
        try { $times = @([IO.File]::ReadAllLines($file) | ForEach-Object { ConvertTo-Utc $_ } | Where-Object { $_ -and $_ -le $now -and ($now - $_).TotalHours -lt 2 }) }
        catch { $times = @() }
    }
    $step = Get-ConflictStep ([datetime[]]$times) $now
    if ($step -eq 'restart') { $times += $now }
    try { [IO.File]::WriteAllLines($file, [string[]]@($times | ForEach-Object { $_.ToString('o') })) } catch { }
    if ($step -eq 'wait') {
        $next = ($times | Sort-Object | Select-Object -Last 1).AddMinutes(15)
        Log ('Clash Verge core runs beside ' + $coreHost.name + ' core again; it was stopped twice within 10 minutes, so it is left until ' +
            $next.ToLocalTime().ToString('HH:mm') + '. Quit Clash Verge or turn off its start at login')
        return $false
    }
    return $true
}
# blocked.log lines for the drops of one run (oldest first): per program, tab-separated: the first
# drop's UTC time, the program ('?' when WFP had none), how many, one address it wanted, the last
# drop's UTC time.
function Format-Blocked([object[]]$Drops) {
    $f = 'yyyy-MM-dd"T"HH:mm:ss"Z"'
    $sorted = @($Drops | Sort-Object Time)
    foreach ($g in ($sorted | Group-Object { if ($_.App) { $_.App } else { '?' } })) {
        $first = $g.Group[0]
        $last = $g.Group[$g.Count - 1]
        $first.Time.ToString($f, [Globalization.CultureInfo]::InvariantCulture) + "`t" + $g.Name + "`t" + $g.Count + "`t" +
            $first.Remote + ':' + $first.Port + '/' + $first.Protocol + "`t" + $last.Time.ToString($f, [Globalization.CultureInfo]::InvariantCulture)
    }
}
function Read-UtcFile([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return $null }
    try {
        return [datetime]::Parse(([System.IO.File]::ReadAllText($Path)).Trim(), [Globalization.CultureInfo]::InvariantCulture,
            [Globalization.DateTimeStyles]::RoundtripKind).ToUniversalTime()
    } catch { return $null }
}
$setupPattern = '(?i)verge.*(setup|install)|clash-verge-service-(un)?install'
if ($coreHost -and $coreHost.setup) { $setupPattern = $coreHost.setup }
function Get-VergeSetup {
    return @(Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.ProcessName -match $setupPattern } |
        ForEach-Object { $_.ProcessName } | Select-Object -Unique)
}

try {
    # One run at a time: both tasks start at boot, and pause.ps1 runs this script too. Two runs
    # at once could undo each other's work (one taking the filters off for direct access while
    # the other puts them back). A run waits for the other (at most 2 minutes, then goes ahead).
    # Ending the process releases it, whichever way this script ends.
    $runMutex = New-SharedMutex 'Global\ExitLockWatchdog'
    if ($runMutex) { try { [void]$runMutex.WaitOne(120000) } catch [System.Threading.AbandonedMutexException] { } }
    Stop-IfOff
    Stop-IfPaused
    # wfp.cs from its DLL, compiled once (corehost.ps1 Import-WfpGuard); an older corehost.ps1
    # next to this script has no such helper: compiled as before.
    if (-not ('ExitLockWfp.Guard' -as [type])) {
        if (Get-Command Import-WfpGuard -ErrorAction SilentlyContinue) {
            $how = Import-WfpGuard (Join-Path $PSScriptRoot 'wfp.cs') $guard
            if ($how -eq 'built') { Log ('wfp.cs compiled once to ' + (Split-Path -Leaf (Get-WfpDllPath (Join-Path $PSScriptRoot 'wfp.cs') $guard))) }
            elseif ($how -eq 'source') { Log 'wfp.cs compiled for this run only (its DLL could not be written or loaded)' }
        } else { Add-Type -Path (Join-Path $PSScriptRoot 'wfp.cs') }
    }

    # 0. Clash Verge quit (see Get-VergeStep). verge-gone.txt: when it was first seen closed;
    #    verge-closed.txt: the filters are off because it is quit (the app reads it). Both UTC.
    $strictFile = Join-Path $guard 'strict-verge.txt'
    $goneFile = Join-Path $guard 'verge-gone.txt'
    $quitFile = Join-Path $guard 'verge-closed.txt'
    $gui = $null; $core = $null; $logonAt = $null; $guiExe = ''
    try {
        if ($coreHost) {
            # ExitLock's own core has no window to quit: it is never "quit on purpose".
            $gui = if (@($coreHost.guiproc).Count -eq 0) { $true } else { [bool](Get-Process -Name $coreHost.guiproc -ErrorAction SilentlyContinue) }
            $core = [bool](Get-Process -Name $coreHost.coreproc -ErrorAction SilentlyContinue)
        } else {
            $gp = @(Get-Process -Name 'clash-verge' -ErrorAction SilentlyContinue)
            $gui = $gp.Count -gt 0
            $guiExe = [string](@($gp | Where-Object { $_.Path } | ForEach-Object { $_.Path }) | Select-Object -First 1)
            $core = [bool](Get-Process -Name 'verge-mihomo', 'verge-mihomo-alpha' -ErrorAction SilentlyContinue)
        }
        if (-not $core) { $core = [bool](Get-NetAdapter -Name (Get-TunName $tunCfg) -ErrorAction SilentlyContinue | Where-Object { [string]$_.Status -eq 'Up' }) }
    } catch { $gui = $null; $core = $null }
    try {
        # Signed in since: the oldest Explorer (none at the sign-in screen).
        $shells = @(Get-CimInstance Win32_Process -Filter "Name='explorer.exe'" -ErrorAction Stop | ForEach-Object { $_.CreationDate } | Where-Object { $_ } | Sort-Object)
        if ($shells.Count -gt 0) { $logonAt = ([datetime]$shells[0]).ToUniversalTime() }
    } catch { $logonAt = $null }
    $now = [datetime]::UtcNow
    $wasOpen = Test-Path -LiteralPath $quitFile
    # Seen running in this sign-in (verge-seen.txt, Update-VergeSeen), and still installed.
    $seenFile = Join-Path $guard 'verge-seen.txt'
    $seenSt = Read-KeyFile $seenFile
    $logonKey = if ($logonAt) { $logonAt.ToString('o') } else { '' }
    $seenChanged = Update-VergeSeen $seenSt $logonKey (($gui -eq $true) -or ($core -eq $true)) $guiExe
    $installed = $true
    if ($gui -eq $false -and $core -eq $false) { $installed = Test-VergeInstalled ([string]$seenSt['exe']) }
    $vstep = Get-VergeStep (Test-Path -LiteralPath $strictFile) $gui $core (Read-UtcFile $goneFile) $logonAt $now ([string[]](Get-VergeSetup)) $wasOpen ($seenSt['seen'] -eq '1') $installed
    $vergeOpen = $vstep -eq 'open'
    $vname = if ($coreHost) { $coreHost.name } else { 'Clash Verge' }
    if ($vstep -eq 'notseen' -and $seenSt['said'] -ne '1') {
        Log ($vname + ' has not started since sign-in; filters stay')
        $seenSt['said'] = '1'
        $seenChanged = $true
    }
    if ($seenChanged) { Write-KeyFile $seenFile $seenSt }
    # verge-uninstalled.txt: the filters stay because it is uninstalled (the app says so).
    $uninstFile = Join-Path $guard 'verge-uninstalled.txt'
    if ($vstep -eq 'uninstalled') {
        if (-not (Test-Path -LiteralPath $uninstFile)) {
            try { [System.IO.File]::WriteAllText($uninstFile, $now.ToString('o')) } catch { }
            Log ($vname + ' is gone from where it ran and from its usual folders: taken as uninstalled, the filters stay')
        }
    } elseif ($vstep -ne 'unknown' -and (Test-Path -LiteralPath $uninstFile)) {
        Remove-Item -LiteralPath $uninstFile -Force -ErrorAction SilentlyContinue
    }
    if ($vstep -eq 'note') {
        try { [System.IO.File]::WriteAllText($goneFile, $now.ToString('o')) } catch { }
        Log 'Clash Verge and its core are not running; the filters come off if it stays closed'
    } elseif ($vstep -ne 'wait' -and -not $vergeOpen) {
        if (Test-Path -LiteralPath $goneFile) { Remove-Item -LiteralPath $goneFile -Force -ErrorAction SilentlyContinue }
        if ($wasOpen) {
            Remove-Item -LiteralPath $quitFile -Force -ErrorAction SilentlyContinue
            Log ('direct access ends (' + $vstep + '); the filters go back')
        }
    }

    # 1. The WFP filters. The plan has the existing core programs and the TUN address (from the
    #    adapter when it is up, else the one the installed filters use).
    $paths = @(
        'C:\ProgramData\clash-verge-service\cores\verge-mihomo.exe',
        'C:\ProgramData\clash-verge-service\cores\verge-mihomo-alpha.exe',
        'C:\ProgramData\clash-verge-service\bin\clash-verge-service.exe',
        (Join-Path $ClashVergeDir 'verge-mihomo.exe'),
        (Join-Path $ClashVergeDir 'verge-mihomo-alpha.exe'),
        (Join-Path $ClashVergeDir 'resources\clash-verge-service.exe'),
        (Join-Path $ClashVergeDir 'clash-verge.exe')
    )
    if ($coreHost) { $paths = @($coreHost.allow) }
    $directFile = Join-Path $guard 'direct-apps.txt'
    $direct = @()
    if (Test-Path -LiteralPath $directFile) {
        $direct = @(Get-Content -LiteralPath $directFile -Encoding UTF8 -ErrorAction SilentlyContinue | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    }
    $plan = [ExitLockWfp.Guard]::MakePlan([string[]]$paths, (Get-TunName $tunCfg), [string[]]$direct)
    if ($vergeOpen) {
        $s = [ExitLockWfp.Guard]::Read()
        if ($s.SubLayer -or $s.Filters -gt 0 -or $s.BootFilters -gt 0) {
            Stop-IfOff
            Stop-IfPaused
            if (-not $wasOpen) { [System.IO.File]::WriteAllText($quitFile, $now.ToString('o')) }
            try {
                $n = [ExitLockWfp.Guard]::Remove()
                $after = [ExitLockWfp.Guard]::Read()
                if (-not $after.Known -or $after.SubLayer -or $after.Filters -gt 0 -or $after.BootFilters -gt 0) { throw ('still there: ' + $after) }
            } catch {
                # Still filtered: the app must not say the network is direct.
                Remove-Item -LiteralPath $quitFile -Force -ErrorAction SilentlyContinue
                throw ('WFP filters could not be removed for direct access: ' + $_)
            }
            Log ('Clash Verge was quit: WFP filters removed (' + $n + '); direct access until it runs again')
        } else {
            if (-not $wasOpen) { [System.IO.File]::WriteAllText($quitFile, $now.ToString('o')) }
            Log 'Clash Verge is quit: filters left off'
        }
    } else {
        $diff = [ExitLockWfp.Guard]::Verify($plan)
        if ($diff) {
            # Last look at the flag and the pause: off.ps1 or pause.ps1 may have started meanwhile.
            Stop-IfOff
            Stop-IfPaused
            [ExitLockWfp.Guard]::Apply($plan)
            $after = [ExitLockWfp.Guard]::Verify($plan)
            if ($after) { throw ('WFP filters repaired but still not right: ' + $after) }
            if ($script:pauseOver) { Log ('WFP filters back after the pause; now ' + $plan) }
            elseif ($wasOpen) { Log ('WFP filters back (' + $vstep + '); now ' + $plan) }
            else { Log ('WFP filters repaired (' + $diff + '); now ' + $plan) }
        } else {
            Log 'WFP filters verified'
        }
        # What is in place now: a failed install puts it back (corehost.ps1 Save-GoodPlan).
        if (Get-Command Save-GoodPlan -ErrorAction SilentlyContinue) { Save-GoodPlan $plan }
    }
    Stop-IfOff

    # 2. Clash Verge's service (see Get-ServiceStep), or ExitLock's own core (Get-CoreTaskStep).
    $svcSince = Join-Path $guard 'service-stopped.txt'
    if ($coreHost -and $coreHost.task) {
        $svcLabel = $coreHost.name + ' core'
        $status = if (Get-Process -Name $coreHost.coreproc -ErrorAction SilentlyContinue) { 'Running' } else { 'Stopped' }
        if (Test-Path -LiteralPath $svcSince) { Remove-Item -LiteralPath $svcSince -Force -ErrorAction SilentlyContinue }
        $step = Get-CoreTaskStep $status ($status -eq 'Stopped' -and (Test-CoreInstalling))
        if ($step -eq 'setup') {
            Log ($svcLabel + ' is stopped; left alone while it is installed, updated or restarted')
        } elseif ($step -eq 'start') {
            $mutex = Enter-CoreStart
            if ($mutex) {
                try {
                    Start-ScheduledTask -TaskName $coreHost.task -ErrorAction Stop
                    Log ($svcLabel + ' was not running; started it')
                } catch {
                    Log ($svcLabel + ' is stopped; could not start it: ' + $_.Exception.Message)
                } finally {
                    $mutex.ReleaseMutex()
                    $mutex.Dispose()
                }
            }
        }
    } else {
        $svcName = 'clash_verge_service'
        $svcLabel = 'Clash Verge service'
        if ($coreHost) { $svcName = [string]$coreHost.service; $svcLabel = $coreHost.name + ' service' }
        $svc = if ($svcName) { Get-Service -Name $svcName -ErrorAction SilentlyContinue } else { $null }
        $status = if ($svc) { [string]$svc.Status } else { '' }
        $startType = if ($svc) { [string]$svc.StartType } else { '' }
        $vergeUp = if ($coreHost) { $gui -ne $false } else { [bool](Get-Process -Name 'clash-verge' -ErrorAction SilentlyContinue) }
        $since = $null
        $setup = @()
        $testing = $false
        if ($status -eq 'Stopped') {
            try {
                $since = [datetime]::Parse(([System.IO.File]::ReadAllText($svcSince)).Trim(), [Globalization.CultureInfo]::InvariantCulture,
                    [Globalization.DateTimeStyles]::RoundtripKind).ToUniversalTime()
            } catch { $since = $null }
            $setup = @(Get-VergeSetup)
            $test = Join-Path $guard 'service-test.txt'
            $testing = (Test-Path -LiteralPath $test) -and (((Get-Date) - (Get-Item -LiteralPath $test).LastWriteTime).TotalMinutes -lt 10)
        }
        $now = [datetime]::UtcNow
        $step = Get-ServiceStep $status $startType $vergeUp $since $now ([string[]]$setup) $testing
        if ($step -eq 'clear') {
            if (Test-Path -LiteralPath $svcSince) { Remove-Item -LiteralPath $svcSince -Force -ErrorAction SilentlyContinue }
        } elseif ($step -eq 'note') {
            [System.IO.File]::WriteAllText($svcSince, $now.ToString('o'))
            Log ($svcLabel + ' is stopped (start type ' + $startType + ', ' + $(if ($coreHost) { $coreHost.name } else { 'Clash Verge' }) + ' ' + $(if ($vergeUp) { 'open' } else { 'closed' }) + '); starting it if it stays stopped')
        } elseif ($step -eq 'setup') {
            Log ($svcLabel + ' is stopped; left alone while ' + ($setup -join ',') + ' runs')
        } elseif ($step -eq 'test') {
            Log ($svcLabel + ' is stopped by the disruptive acceptance; left alone')
        } elseif ($step -eq 'start') {
            try {
                Start-Service -Name $svcName -ErrorAction Stop
                Remove-Item -LiteralPath $svcSince -Force -ErrorAction SilentlyContinue
                Log ($svcLabel + ' was stopped since ' + $since.ToLocalTime().ToString('HH:mm:ss') + '; started it')
            } catch { Log ($svcLabel + ' is stopped; could not start it: ' + $_.Exception.Message) }
        }
    }

    # 2a. Clash Verge's core beside the chosen one: its service starts it at boot by itself, and
    #     it then holds the TUN address and the proxy port the chosen core needs. It is stopped,
    #     its service kept from starting at boot (Stop-VergeService), and ExitLock's own core
    #     started again, as it does not take the address or the port once they are free. Not
    #     every minute when it keeps coming back: see Test-ConflictRestart (the app warns).
    if ($coreHost -and (Get-Command Stop-VergeService -ErrorAction SilentlyContinue) -and (Test-VergeCore) -and (Test-ConflictRestart)) {
        $mutex = Enter-CoreStart
        if ($mutex) {
            try {
                Log ('Clash Verge core runs beside ' + $coreHost.name + ' core, holding its TUN address and proxy port; stopping it')
                foreach ($l in (Stop-VergeService)) { Log ('  ' + $l) }
                if ($coreHost.kind -eq 'builtin' -and $coreHost.task -and $status -eq 'Running') {
                    $tunName = if ($coreHost.tun) { [string]$coreHost.tun } else { $BuiltinTun }
                    $up = Restart-BuiltinCore $tunName
                    Log ('  ' + $coreHost.name + ' core started again: ' + $(if ($up) { 'TUN up' } else { 'still no TUN' }))
                }
            } catch {
                Log ('  could not finish: ' + $_.Exception.Message)
            } finally {
                $mutex.ReleaseMutex()
                $mutex.Dispose()
            }
        }
    }

    # 2b. ExitLock's own core running without its TUN (see Get-NoTunStep). core-notun.txt: when
    #     that was first seen in this boot, the starts since and the last one. The first start
    #     that does not help keeps what the core says in this log.
    $noTunFile = Join-Path $guard 'core-notun.txt'
    if ($coreHost -and $coreHost.kind -eq 'builtin' -and $coreHost.task -and (Get-Command Get-BuiltinCoreSays -ErrorAction SilentlyContinue)) {
        if ($status -eq 'Running') { Repair-BuiltinTun $noTunFile }
    } elseif (Test-Path -LiteralPath $noTunFile) {
        Remove-Item -LiteralPath $noTunFile -Force -ErrorAction SilentlyContinue
    }

    # 3. Self-heal both watchdog tasks: ExitLock every minute, ExitLockRepair every 5. The task
    #    objects to register are made only when one needs it (they cost time every minute).
    foreach ($t in @(@{ Name = 'ExitLock'; Every = 1 }, @{ Name = 'ExitLockRepair'; Every = 5 })) {
        Stop-IfOff
        $task = Get-ScheduledTask -TaskName $t.Name -ErrorAction SilentlyContinue
        $needRegister = (-not $task) -or ($task.State -eq 'Disabled') -or
            ([bool]$task.Settings.DisallowStartIfOnBatteries) -or ([bool]$task.Settings.StopIfGoingOnBatteries) -or
            ([string]$task.Principal.UserId -ne 'SYSTEM') -or ([string]$task.Principal.RunLevel -ne 'Highest')
        if ($needRegister) {
            $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Minutes 5) -MultipleInstances IgnoreNew
            $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument '-NoProfile -ExecutionPolicy Bypass -File "C:\Program Files\ExitLock\watchdog.ps1"'
            $principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
            $triggers = @((New-ScheduledTaskTrigger -AtStartup),
                (New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes($t.Every) -RepetitionInterval (New-TimeSpan -Minutes $t.Every)))
            Register-ScheduledTask -TaskName $t.Name -Action $action -Trigger $triggers -Principal $principal -Settings $settings -Description 'ExitLock watchdog' -Force | Out-Null
            Log ('task registered/repaired: ' + $t.Name)
        }
    }
    # 4. What the filters stopped, for the app's 记录 page: the connections ExitLock's own block
    #    filters dropped since the last run, one line per program (UTC time, program, count, one
    #    address it wanted, the last time). Last and on its own: it never holds up the steps above,
    #    and a failure here is only logged. The engine keeps drop events only while its net event
    #    collection is on; when it was off, turn it on and note that (restore turns it off again).
    $mtx = $null
    try {
        $mtx = New-SharedMutex 'Global\ExitLockBlockedLog'
        if ($mtx -and $mtx.WaitOne(0)) {
            $blockedLog = Join-Path $guard 'blocked.log'
            $blockedMark = Join-Path $guard 'blocked-since.txt'
            $ne = [ExitLockWfp.Guard]::NetEventsOn()
            if ($ne -eq $false) {
                [ExitLockWfp.Guard]::SetNetEvents($true)
                [System.IO.File]::WriteAllText((Join-Path $guard 'netevents-on.txt'), [datetime]::UtcNow.ToString('o'))
                Log 'WFP drop events: collection turned on (it was off)'
            }
            $until = [datetime]::UtcNow
            $from = Read-UtcFile $blockedMark
            if (-not $from -or $from -gt $until -or ($until - $from).TotalHours -gt 24) { $from = $until.AddMinutes(-2) }
            $drops = @([ExitLockWfp.Guard]::BlockedSince($from, 20000))
            if ($drops.Count -gt 0) {
                $lines = @(Format-Blocked $drops)
                [System.IO.File]::AppendAllText($blockedLog, (($lines -join "`r`n") + "`r`n"), (New-Object System.Text.UTF8Encoding($false)))
                # Kept to about the last 30 days of lines (the app shows 30 days).
                if ((Get-Item -LiteralPath $blockedLog).Length -gt 2MB) {
                    $keep = @(Get-Content -LiteralPath $blockedLog -Encoding UTF8 | Select-Object -Last 15000)
                    [System.IO.File]::WriteAllLines($blockedLog, [string[]]$keep, (New-Object System.Text.UTF8Encoding($false)))
                }
                # the newest event read, so the next run starts after it
                $until = ($drops | Sort-Object Time | Select-Object -Last 1).Time.AddTicks(1)
            }
            [System.IO.File]::WriteAllText($blockedMark, $until.ToString('o'))
        }
    } catch {
        Log ('WFP drop events not read: ' + $_.Exception.Message)
    } finally {
        if ($mtx) { try { $mtx.ReleaseMutex() } catch { }; $mtx.Dispose() }
    }
    Log 'watchdog OK'
} catch {
    # The line too: a fault seen once (as at boot) can then be found.
    $at = ''
    try { if ($_.InvocationInfo -and $_.InvocationInfo.ScriptLineNumber -gt 0) { $at = ' (line ' + $_.InvocationInfo.ScriptLineNumber + ')' } } catch { }
    Log ("FAIL: " + $_ + $at)
    exit 1
}
