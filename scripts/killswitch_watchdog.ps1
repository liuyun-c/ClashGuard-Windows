<#
  ClashGuard watchdog: runs as SYSTEM at startup, every minute (task ClashGuard) and every
  5 minutes (task ClashGuardRepair). Puts the WFP filters back in one transaction when any is
  missing, disabled or different from what this machine needs (a new Clash core path, a TUN
  address that changed, the programs in direct-apps.txt), starts Clash Verge's service when
  it stays stopped, and re-registers its own tasks.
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
$guard = 'C:\Program Files\ClashGuard'
$flag = Join-Path $guard 'off.flag'
$log = Join-Path $guard 'watchdog.log'
function Log($m) {
    $ts = Get-Date -Format 'yyyy-MM-dd HH:mm:ss'
    $line = "$ts $m"
    # Two tasks can overlap; serialize appends with a named mutex.
    $mtx = $null
    try {
        $mtx = New-Object System.Threading.Mutex($false, 'ClashGuardLogMutex')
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

try {
    Stop-IfOff
    Stop-IfPaused
    if (-not ('ClashGuardWfp.Guard' -as [type])) { Add-Type -Path (Join-Path $PSScriptRoot 'wfp.cs') }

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
    $directFile = Join-Path $guard 'direct-apps.txt'
    $direct = @()
    if (Test-Path -LiteralPath $directFile) {
        $direct = @(Get-Content -LiteralPath $directFile -Encoding UTF8 -ErrorAction SilentlyContinue | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    }
    $plan = [ClashGuardWfp.Guard]::MakePlan([string[]]$paths, 'Meta', [string[]]$direct)
    $diff = [ClashGuardWfp.Guard]::Verify($plan)
    if ($diff) {
        # Last look at the flag and the pause: off.ps1 or pause.ps1 may have started meanwhile.
        Stop-IfOff
        Stop-IfPaused
        [ClashGuardWfp.Guard]::Apply($plan)
        $after = [ClashGuardWfp.Guard]::Verify($plan)
        if ($after) { throw ('WFP filters repaired but still not right: ' + $after) }
        if ($script:pauseOver) { Log ('WFP filters back after the pause; now ' + $plan) }
        else { Log ('WFP filters repaired (' + $diff + '); now ' + $plan) }
    } else {
        Log 'WFP filters verified'
    }
    Stop-IfOff

    # 2. Clash Verge's service (see Get-ServiceStep).
    $svcSince = Join-Path $guard 'service-stopped.txt'
    $svc = Get-Service -Name 'clash_verge_service' -ErrorAction SilentlyContinue
    $status = if ($svc) { [string]$svc.Status } else { '' }
    $startType = if ($svc) { [string]$svc.StartType } else { '' }
    $vergeUp = [bool](Get-Process -Name 'clash-verge' -ErrorAction SilentlyContinue)
    $since = $null
    $setup = @()
    $testing = $false
    if ($status -eq 'Stopped') {
        try {
            $since = [datetime]::Parse(([System.IO.File]::ReadAllText($svcSince)).Trim(), [Globalization.CultureInfo]::InvariantCulture,
                [Globalization.DateTimeStyles]::RoundtripKind).ToUniversalTime()
        } catch { $since = $null }
        $setup = @(Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.ProcessName -match '(?i)verge.*(setup|install)|clash-verge-service-(un)?install' } |
            ForEach-Object { $_.ProcessName } | Select-Object -Unique)
        $test = Join-Path $guard 'service-test.txt'
        $testing = (Test-Path -LiteralPath $test) -and (((Get-Date) - (Get-Item -LiteralPath $test).LastWriteTime).TotalMinutes -lt 10)
    }
    $now = [datetime]::UtcNow
    $step = Get-ServiceStep $status $startType $vergeUp $since $now ([string[]]$setup) $testing
    if ($step -eq 'clear') {
        if (Test-Path -LiteralPath $svcSince) { Remove-Item -LiteralPath $svcSince -Force -ErrorAction SilentlyContinue }
    } elseif ($step -eq 'note') {
        [System.IO.File]::WriteAllText($svcSince, $now.ToString('o'))
        Log ('Clash Verge service is stopped (start type ' + $startType + ', Clash Verge ' + $(if ($vergeUp) { 'open' } else { 'closed' }) + '); starting it if it stays stopped')
    } elseif ($step -eq 'setup') {
        Log ('Clash Verge service is stopped; left alone while ' + ($setup -join ',') + ' runs')
    } elseif ($step -eq 'test') {
        Log 'Clash Verge service is stopped by the disruptive acceptance; left alone'
    } elseif ($step -eq 'start') {
        try {
            Start-Service -Name 'clash_verge_service' -ErrorAction Stop
            Remove-Item -LiteralPath $svcSince -Force -ErrorAction SilentlyContinue
            Log ('Clash Verge service was stopped since ' + $since.ToLocalTime().ToString('HH:mm:ss') + '; started it')
        } catch { Log ('Clash Verge service is stopped; could not start it: ' + $_.Exception.Message) }
    }

    # 3. Self-heal both watchdog tasks.
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Minutes 5) -MultipleInstances IgnoreNew
    $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument '-NoProfile -ExecutionPolicy Bypass -File "C:\Program Files\ClashGuard\watchdog.ps1"'
    $principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    $tasks = @(
        @{ Name = 'ClashGuard'; Triggers = @((New-ScheduledTaskTrigger -AtStartup), (New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) -RepetitionInterval (New-TimeSpan -Minutes 1))) },
        @{ Name = 'ClashGuardRepair'; Triggers = @((New-ScheduledTaskTrigger -AtStartup), (New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(5) -RepetitionInterval (New-TimeSpan -Minutes 5))) }
    )
    foreach ($t in $tasks) {
        Stop-IfOff
        $task = Get-ScheduledTask -TaskName $t.Name -ErrorAction SilentlyContinue
        $needRegister = (-not $task) -or ($task.State -eq 'Disabled') -or
            ([bool]$task.Settings.DisallowStartIfOnBatteries) -or ([bool]$task.Settings.StopIfGoingOnBatteries) -or
            ([string]$task.Principal.UserId -ne 'SYSTEM') -or ([string]$task.Principal.RunLevel -ne 'Highest')
        if ($needRegister) {
            Register-ScheduledTask -TaskName $t.Name -Action $action -Trigger $t.Triggers -Principal $principal -Settings $settings -Description 'ClashGuard watchdog' -Force | Out-Null
            Log ('task registered/repaired: ' + $t.Name)
        }
    }
    Log 'watchdog OK'
} catch {
    Log ("FAIL: " + $_)
    exit 1
}
