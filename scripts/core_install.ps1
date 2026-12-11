#Requires -RunAsAdministrator
<#
  ExitLock's own core: mihomo, run as SYSTEM by the scheduled task ExitLockCore at
  startup, so its TUN works without Clash Verge or any other client.

    core_install.ps1 -ConfigFile <config.yaml> -ProfileFile <profile.yaml> -UserSid <sid>
        puts the core in C:\Program Files\ExitLock\core (admin-only), its home with the
        config in C:\ProgramData\ExitLock\core (the signed-in user may change it: ExitLock
        writes the profile there and reloads the core through its API), registers and starts the
        task, waits for the TUN, then records the choice in core-host.txt (corehost.ps1).
        Clash Verge is quit first (window, service, core) and kept from starting at login.
    core_install.ps1 -Update -CoreSource <exe>
        a newer core: checked with -t against the config, swapped in, the task restarted.
    core_install.ps1 -Restart
        the task stopped and started again; exit 0 once the TUN is up and the proxy port listens.
    core_install.ps1 -Client
        another client's core as it runs now (Mihomo Party, FlClash ...): found (corehost.ps1
        Find-ClientCore) and recorded in core-host.txt; the built-in core, if any, and Clash Verge
        are stopped first.
    core_install.ps1 -Remove
        stops and unregisters the task and forgets the choice (Clash Verge is guarded again, its
        start at login and its service back as they were);
        the files stay unless -Purge. Run it with protection off, or deploy afterwards.

  mihomo is GPL-3.0 (https://github.com/MetaCubeX/mihomo); its license is copied next to it.
#>
param(
    [string]$ConfigFile = '',
    [string]$ProfileFile = '',
    # Windows on ARM: the arm64 build in core\arm64\ (PowerShell may run emulated there, so both variables).
    [string]$CoreSource = (Join-Path (Split-Path -Parent $PSScriptRoot) $(if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64' -or $env:PROCESSOR_ARCHITEW6432 -eq 'ARM64') { 'core\arm64\exitlock-mihomo.exe' } else { 'core\exitlock-mihomo.exe' })),
    [string]$UserSid = '',
    # The signed-in user's AppData\Roaming: Clash Verge's geo databases are copied from there when
    # it has them (the core would download them on its first start otherwise).
    [string]$UserAppData = $env:APPDATA,
    [switch]$Update,
    # -Update: the SHA-256 the new core must have (ExitLock checked the download against GitHub's).
    [string]$Sha256 = '',
    [switch]$Client,
    [switch]$Restart,
    [switch]$Remove,
    [switch]$Purge
)
$ErrorActionPreference = 'Stop'
# An install from when this program was called ClashGuard: taken over before the folders below
# are made (migrate_legacy.ps1; nothing to do returns at once).
if (-not $Update -and (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'migrate_legacy.ps1'))) {
    $global:LASTEXITCODE = 0
    & (Join-Path $PSScriptRoot 'migrate_legacy.ps1')
    if ($LASTEXITCODE -and $LASTEXITCODE -ne 0) { Write-Host 'FAIL: taking over the ClashGuard install failed'; exit 1 }
}
. (Join-Path $PSScriptRoot 'corehost.ps1')
$guard = 'C:\Program Files\ExitLock'
$log = Join-Path $guard 'core-install.log'
New-Item -ItemType Directory -Path $guard -Force | Out-Null
function Log($m) {
    $ts = Get-Date -Format 'yyyy-MM-dd HH:mm:ss'
    "$ts $m" | Out-File $log -Append -Encoding utf8
    Write-Host $m
}
function Fail($m) {
    Log "FAIL: $m"
    exit 1
}
$exe = Join-Path $BuiltinCoreDir $BuiltinCoreExe
$homeDir = $BuiltinHome
$config = Join-Path $homeDir 'config.yaml'
$coreName = [IO.Path]::GetFileNameWithoutExtension($BuiltinCoreExe)

function Stop-Core {
    try { Stop-ScheduledTask -TaskName $BuiltinTask -ErrorAction SilentlyContinue } catch { }
    Get-Process -Name $coreName -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    for ($i = 0; $i -lt 20 -and (Get-Process -Name $coreName -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 250 }
}

# A config the core accepts: mihomo -t (the geo databases must be in its home for GEOSITE rules).
function Test-CoreConfig([string]$Core, [string]$File) {
    # What it writes to stderr is text to read here, not an error that ends this script.
    $ErrorActionPreference = 'Continue'
    $out = (& $Core -t -d $homeDir -f $File 2>&1 | ForEach-Object { [string]$_ }) -join "`n"
    if ($LASTEXITCODE -ne 0 -or $out -notmatch 'test is successful') {
        $lines = @($out -split "`r?`n" | Where-Object { $_ -match 'level=(error|fatal)|error|failed' } | Select-Object -First 3)
        if ($lines.Count -eq 0) { $lines = @($out -split "`r?`n" | Where-Object { $_.Trim() } | Select-Object -First 1) }
        return ('config test failed (exit ' + $LASTEXITCODE + '): ' + ($lines -join ' / ').Trim())
    }
    return $null
}

# Its first line of -v ('' when it does not run).
function Get-CoreVersion([string]$Core) {
    $ErrorActionPreference = 'Continue'
    try { return [string](& $Core -v 2>&1 | Select-Object -First 1) } catch { return '' }
}

function Register-CoreTask {
    $action = New-ScheduledTaskAction -Execute $exe -Argument ('-d "' + $homeDir + '" -f "' + $config + '"') -WorkingDirectory $homeDir
    $trigger = New-ScheduledTaskTrigger -AtStartup
    $principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    # No time limit, normal priority (a task runs below normal by default), and started again
    # within a minute when it stops (the watchdog also starts it if it stays stopped).
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -DontStopOnIdleEnd `
        -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1) -MultipleInstances IgnoreNew -Priority 4
    Register-ScheduledTask -TaskName $BuiltinTask -Action $action -Trigger $trigger -Principal $principal -Settings $settings `
        -Description 'ExitLock core (mihomo, GPL-3.0)' -Force | Out-Null
}

# Started: the core runs, its TUN is up and its proxy port listens. '' or what is missing.
function Wait-CoreUp([int]$Port, [int]$Seconds) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    $miss = ''
    while ((Get-Date) -lt $deadline) {
        $miss = ''
        if (-not (Get-Process -Name $coreName -ErrorAction SilentlyContinue)) { $miss = 'the core is not running' }
        elseif (-not (Get-NetAdapter -Name $BuiltinTun -ErrorAction SilentlyContinue | Where-Object { [string]$_.Status -eq 'Up' })) { $miss = 'TUN ' + $BuiltinTun + ' not up' }
        elseif (-not (Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue)) { $miss = 'proxy port ' + $Port + ' not listening' }
        if (-not $miss) { return '' }
        Start-Sleep -Milliseconds 500
    }
    return $miss
}

# The core did not come up from its task: what it says when run here, kept in the log, then the
# task started again (the watchdog keeps trying too).
function Write-CoreSays {
    $r = Get-BuiltinCoreSays 8
    if ($r.Up) { Log '  run here, the core brought its TUN up (only its start from the task failed)' }
    elseif ($r.Exited) { Log '  run here, the core quit by itself' }
    $lines = @($r.Lines)
    if ($lines.Count -eq 0) { Log '  core: no error in its output' }
    foreach ($l in $lines) { Log ('  core: ' + $l) }
    Start-ScheduledTask -TaskName $BuiltinTask -ErrorAction SilentlyContinue
}

function Get-ConfigPort([string]$File) {
    $p = 0
    if ([int]::TryParse((Get-YamlTop ([IO.File]::ReadAllText($File)) 'mixed-port'), [ref]$p) -and $p -gt 0) { return $p }
    return 7897
}

# Clash Verge, when another core is chosen: its window, service and core stopped (quitting its
# window leaves the core running, and its TUN would take this PC's traffic from the chosen
# core's), and its start at login turned off (verge.yaml, and the Run entry, kept in
# verge-autostart.txt for -Remove). Its service starts on demand only (Stop-VergeService): it
# starts its last core at boot by itself, window or not.
$vergeData = Join-Path $UserAppData 'io.github.clash-verge-rev.clash-verge-rev'
$runKey = if ($UserSid) { 'Registry::HKEY_USERS\' + $UserSid + '\Software\Microsoft\Windows\CurrentVersion\Run' } else { 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' }
$autostartFile = Join-Path $guard 'verge-autostart.txt'
$vergeRunName = 'Clash Verge'

function Set-VergeAutoLaunch([string]$Value) {
    $vy = Join-Path $vergeData 'verge.yaml'
    if (-not (Test-Path -LiteralPath $vy)) { return }
    $t = [IO.File]::ReadAllText($vy, [Text.Encoding]::UTF8)
    $n = [regex]::Replace($t, '(?m)^enable_auto_launch:[ \t]*\S+', 'enable_auto_launch: ' + $Value)
    if ($n -ne $t) { [IO.File]::WriteAllText($vy, $n, (New-Object Text.UTF8Encoding($false))); Log ('Clash Verge: enable_auto_launch ' + $Value) }
}

function Stop-Verge {
    $gui = @(Get-Process -Name 'clash-verge' -ErrorAction SilentlyContinue)
    if ($gui.Count -gt 0) { $gui | Stop-Process -Force -ErrorAction SilentlyContinue; Log 'Clash Verge window ended' }
    foreach ($l in (Stop-VergeService)) { Log $l }
    Set-VergeAutoLaunch 'false'
    $run = Get-ItemProperty -LiteralPath $runKey -Name $vergeRunName -ErrorAction SilentlyContinue
    if ($run) {
        [IO.File]::WriteAllText($autostartFile, [string]$run.$vergeRunName, (New-Object Text.UTF8Encoding($false)))
        Remove-ItemProperty -LiteralPath $runKey -Name $vergeRunName -ErrorAction SilentlyContinue
        Log 'Clash Verge start at login turned off (kept in verge-autostart.txt)'
    }
}

# Back to Clash Verge: its start at login and its service as they were.
function Restore-Verge {
    # The service first: it runs Clash Verge's core and TUN, without which this PC is offline
    # under the kill switch. What fails after it is only logged, so it cannot keep the service off.
    try { $m = Restore-VergeServiceStart; if ($m) { Log $m } }
    catch { Log ('WARN: Clash Verge service start type not restored: ' + $_.Exception.Message) }
    $svc = Get-Service -Name 'clash_verge_service' -ErrorAction SilentlyContinue
    if ($svc -and [string]$svc.Status -eq 'Stopped' -and [string]$svc.StartType -ne 'Disabled') {
        try { Start-Service -Name 'clash_verge_service' -ErrorAction Stop; Log 'Clash Verge service started' }
        catch { Log ('WARN: Clash Verge service not started: ' + $_.Exception.Message) }
    }
    # Its start at login (corehost.ps1), in the signed-in user's Run key when no user was given.
    $sid = $UserSid; $ad = $UserAppData
    if (-not $sid) { $u = Get-SignedInUser; if ($u) { $sid = $u.Sid; if ($u.AppData) { $ad = $u.AppData } } }
    foreach ($l in (Restore-VergeAutostart $sid $ad)) { Log $l }
}

# The WFP filters (when protection is on) let this core out instead of the one before.
function Update-Filters($H) {
    $src = Join-Path $guard 'wfp.cs'
    if (-not (Test-Path -LiteralPath $src)) { return }
    if (-not ('ExitLockWfp.Guard' -as [type])) { Add-Type -Path $src }
    $s = [ExitLockWfp.Guard]::Read()
    if (-not $s.SubLayer -and $s.Filters -eq 0) { return }
    $direct = @()
    $directFile = Join-Path $guard 'direct-apps.txt'
    if (Test-Path -LiteralPath $directFile) {
        $direct = @(Get-Content -LiteralPath $directFile -Encoding UTF8 | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    }
    $plan = [ExitLockWfp.Guard]::MakePlan([string[]]@($H.allow), $H.tun, [string[]]$direct)
    [ExitLockWfp.Guard]::Apply($plan)
    Log ('WFP filters now permit ' + (@($H.allow) -join ', '))
}

if ($Remove) {
    Log 'core remove start'
    Stop-Core
    Unregister-ScheduledTask -TaskName $BuiltinTask -Confirm:$false -ErrorAction SilentlyContinue
    $h = Read-CoreHost
    if ($h) { Remove-Item -LiteralPath $CoreHostFile -Force; Log ('core-host.txt removed (was ' + $h.name + '): Clash Verge is guarded again') }
    Restore-Verge
    if ($Purge) {
        Remove-Item -LiteralPath $BuiltinCoreDir -Recurse -Force -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $homeDir -Recurse -Force -ErrorAction SilentlyContinue
        Log 'core files removed'
    }
    Log 'core remove OK'
    exit 0
}

if ($Client) {
    Log 'core client start'
    $old = Read-CoreHost
    if ($old -and $old.kind -eq 'builtin') {
        # Its TUN would stay up and take the traffic from the client's.
        Stop-Core
        Unregister-ScheduledTask -TaskName $BuiltinTask -Confirm:$false -ErrorAction SilentlyContinue
        Log 'built-in core stopped and its task removed'
        Start-Sleep -Seconds 2
    }
    Stop-Verge
    $found = Find-ClientCore
    if ($found -is [string]) { Fail $found }
    Write-CoreHost $found
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'corehost.ps1') -Destination $guard -Force
    Log ('core: ' + $found.name + ' port=' + $found.port + ' tun=' + $found.tun + ' controller=' + $found.controller + ' config=' + $found.config + ' service=' + $found.service)
    foreach ($p in $found.allow) { Log ('  core program ' + $p) }
    Update-Filters $found
    Log 'core client OK'
    exit 0
}

if ($Restart) {
    Log 'core restart start'
    if (-not (Get-ScheduledTask -TaskName $BuiltinTask -ErrorAction SilentlyContinue)) {
        if (-not (Test-Path -LiteralPath $exe) -or -not (Test-Path -LiteralPath $config)) { Fail 'ExitLock core is not installed' }
        # 0.12.0's off.ps1 removed this task along with the watchdog's: registered again.
        Register-CoreTask
        Log ('task ' + $BuiltinTask + ' was missing; registered again')
    }
    Stop-Core
    Start-ScheduledTask -TaskName $BuiltinTask
    $miss = Wait-CoreUp (Get-ConfigPort $config) 30
    if ($miss) {
        Log ('the core did not come up: ' + $miss)
        Write-CoreSays
        Fail ('the core did not come up: ' + $miss)
    }
    Log 'core restart OK: TUN up, proxy port listening'
    exit 0
}

if ($Update) {
    Log ('core update start: ' + $CoreSource)
    if (-not (Test-Path -LiteralPath $CoreSource)) { Fail ('new core missing: ' + $CoreSource) }
    if (-not (Test-Path -LiteralPath $exe)) { Fail 'ExitLock core is not installed' }
    # Into the admin-only folder before anything runs it: the source is in the user's data folder.
    # Named .new.exe: PowerShell runs only an .exe as a program (an .exe.new opens as a document).
    $new = [IO.Path]::ChangeExtension($exe, '.new.exe')
    Remove-Item -LiteralPath ($exe + '.new') -Force -ErrorAction SilentlyContinue  # left by 0.12.0's update
    Copy-Item -LiteralPath $CoreSource -Destination $new -Force
    if ($Sha256) {
        $got = (Get-FileHash -LiteralPath $new -Algorithm SHA256).Hash
        if ($got -ne $Sha256) { Remove-Item -LiteralPath $new -Force; Fail ('the new core is not the one downloaded (SHA-256 ' + $got + ')') }
    }
    $err = Test-CoreConfig $new $config
    if ($err) { Remove-Item -LiteralPath $new -Force; Fail ('the new core does not accept the config: ' + $err) }
    $ver = Get-CoreVersion $new
    $old = $exe + '.old'
    Stop-Core
    Copy-Item -LiteralPath $exe -Destination $old -Force
    Move-Item -LiteralPath $new -Destination $exe -Force
    Start-ScheduledTask -TaskName $BuiltinTask
    $miss = Wait-CoreUp (Get-ConfigPort $config) 30
    if ($miss) {
        Log ('new core did not come up (' + $miss + '): the old one goes back')
        Stop-Core
        Copy-Item -LiteralPath $old -Destination $exe -Force
        Start-ScheduledTask -TaskName $BuiltinTask
        Fail ('new core did not start: ' + $miss)
    }
    Remove-Item -LiteralPath $old -Force -ErrorAction SilentlyContinue
    Log ('core update OK: ' + $ver)
    exit 0
}

Log 'core install start'
if (-not (Test-Path -LiteralPath $CoreSource)) { Fail ('core missing next to ExitLock: ' + $CoreSource) }
if (-not $ConfigFile -or -not (Test-Path -LiteralPath $ConfigFile)) { Fail ('config missing: ' + $ConfigFile) }
Stop-Verge
# (a config test, -t, is not a core that runs: it ends by itself)
$others = @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue `
    -Filter "Name='verge-mihomo.exe' OR Name='verge-mihomo-alpha.exe' OR Name='mihomo.exe' OR Name='mihomo-alpha.exe' OR Name='FlClashCore.exe'" |
    Where-Object { Test-RunningCoreCommand ([string]$_.CommandLine) })
foreach ($p in $others) {
    Fail ('another Clash core is running (' + [IO.Path]::GetFileNameWithoutExtension([string]$p.Name) + '): quit that client first, two TUN adapters cannot both route this PC')
}

# 1. Files: the core (admin-only) and its home (the user may change the config).
New-Item -ItemType Directory -Path $BuiltinCoreDir -Force | Out-Null
New-Item -ItemType Directory -Path $homeDir -Force | Out-Null
$acl = @('/inheritance:r', '/grant:r', '*S-1-5-18:(OI)(CI)F', '*S-1-5-32-544:(OI)(CI)F')
if ($UserSid) { $acl += ('*' + $UserSid + ':(OI)(CI)M') }
& icacls $homeDir @acl | Out-Null
if ($LASTEXITCODE -ne 0) { Fail ('icacls failed on ' + $homeDir) }
Stop-Core
Copy-Item -LiteralPath $CoreSource -Destination $exe -Force
$srcDir = Split-Path -Parent $CoreSource
foreach ($f in 'LICENSE-mihomo.txt', 'mihomo-source.txt') {
    if (Test-Path -LiteralPath (Join-Path $srcDir $f)) { Copy-Item -LiteralPath (Join-Path $srcDir $f) -Destination (Join-Path $BuiltinCoreDir $f) -Force }
}
Log ('core: ' + $exe + ' ' + (Get-CoreVersion $exe))

# 2. Geo databases from Clash Verge, when it has them and the home does not.
$verge = Join-Path $UserAppData 'io.github.clash-verge-rev.clash-verge-rev'
foreach ($f in 'geosite.dat', 'geoip.dat', 'Country.mmdb', 'ASN.mmdb', 'geoip.metadb') {
    $from = Join-Path $verge $f
    $to = Join-Path $homeDir $f
    if ((Test-Path -LiteralPath $from) -and -not (Test-Path -LiteralPath $to)) { Copy-Item -LiteralPath $from -Destination $to; Log ('copied ' + $f + ' from Clash Verge') }
}

# 3. The config, checked before the core gets it.
Copy-Item -LiteralPath $ConfigFile -Destination $config -Force
if ($ProfileFile -and (Test-Path -LiteralPath $ProfileFile)) { Copy-Item -LiteralPath $ProfileFile -Destination (Join-Path $homeDir 'profile.yaml') -Force }
$err = Test-CoreConfig $exe $config
if ($err) { Fail $err }
$port = Get-ConfigPort $config
$busy = @(Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue)
if ($busy.Count -gt 0) {
    $owner = (Get-Process -Id $busy[0].OwningProcess -ErrorAction SilentlyContinue).ProcessName
    Fail ('proxy port ' + $port + ' is in use by ' + $owner)
}

# 4. The choice, then the filters (when on) and the task.
$h = New-BuiltinHost $port
Write-CoreHost $h
Log ('core-host.txt: builtin, port ' + $port)
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'corehost.ps1') -Destination (Join-Path $guard 'corehost.ps1') -Force
Update-Filters $h
Register-CoreTask
Start-ScheduledTask -TaskName $BuiltinTask
Log 'task ExitLockCore registered and started'
$miss = Wait-CoreUp $port 40
if ($miss) {
    Log ('the core did not come up: ' + $miss)
    Write-CoreSays
    Fail ('the core did not come up: ' + $miss)
}
Log 'core install OK: TUN up, proxy port listening'
exit 0
