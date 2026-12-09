#Requires -RunAsAdministrator
<#
  ClashGuard kill switch: WFP filters in ClashGuard's own sublayer (see wfp.cs).
  Only traffic from the TUN, the Clash core and its service, loopback, DHCP and the local
  network gets out; everything else is refused, including DNS to the router. Windows
  Firewall is not touched: its rules and its on/off switch cannot get around these filters.

  An upgrade from the Windows Firewall kill switch (ClashGuard 0.4 and earlier) first puts
  the WFP filters in place, then puts Windows Firewall back the way it was before ClashGuard.
#>
param(
    [string]$ClashVergeDir = 'C:\Program Files\Clash Verge',
    # deploy.ps1 has just had a 204 through the TUN: the same check is left out here.
    [switch]$EgressChecked,
    # Clash Verge's proxy port (deploy.ps1 reads it from Clash Verge's settings).
    [int]$MixedPort = 7897
)
$ErrorActionPreference = 'Stop'
$log = 'C:\Program Files\ClashGuard\killswitch-install.log'
New-Item -ItemType Directory -Path (Split-Path $log) -Force | Out-Null
# Clash Verge's TUN adapter is named Meta unless renamed in its settings (tun.device in its
# config); its wintun description says Meta or Mihomo either way. Read-TunDevice gives the
# configured name ('' when none); Get-TunName the adapter, one that is up first ('Meta' when
# there is none, so checks and messages read as before).
function Read-TunDevice([string]$Config) {
    # ClashGuard's own core or another client's (corehost.ps1): the adapter it uses.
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
$tunCfg = Join-Path $env:APPDATA 'io.github.clash-verge-rev.clash-verge-rev\clash-verge.yaml'
# ClashGuard's own core or another client's (core-host.txt); $null: Clash Verge.
. (Join-Path $PSScriptRoot 'corehost.ps1')
$coreHost = Read-CoreHost
function Log($m) {
    $ts = Get-Date -Format 'yyyy-MM-dd HH:mm:ss'
    "$ts $m" | Out-File $log -Append -Encoding utf8
    Write-Host $m
}
function Fail($m) {
    Log "FAIL: $m"
    exit 1
}
# A network adapter's status by its name ('' when there is none, or it is disabled). .NET
# answers in a few ms; the first Get-NetAdapter in a process takes most of a second.
function Get-NicStatus([string]$Name) {
    foreach ($n in [Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces()) {
        if ($n.Name -eq $Name) { return [string]$n.OperationalStatus }
    }
    return ''
}
# One 204 request in the background; Wait-Curl gives the HTTP code. Through the proxy chain it
# takes 2 s or more, so other checks run meanwhile.
function Start-Curl([string]$Via, [int]$MaxTime) {
    $psi = New-Object Diagnostics.ProcessStartInfo
    $psi.FileName = Join-Path $env:SystemRoot 'System32\curl.exe'
    $psi.Arguments = $Via + ' -s -o NUL -w %{http_code} --max-time ' + $MaxTime + ' https://www.google.com/generate_204'
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.CreateNoWindow = $true
    return [Diagnostics.Process]::Start($psi)
}
function Wait-Curl($P) {
    $out = $P.StandardOutput.ReadToEnd()
    $P.WaitForExit()
    return $out.Trim()
}

Log 'killswitch install start'
$guard = 'C:\Program Files\ClashGuard'
$core = 'C:\ProgramData\clash-verge-service\cores\verge-mihomo.exe'
if ((Get-NicStatus (Get-TunName $tunCfg)) -ne 'Up') { Fail 'Meta TUN not Up' }
# The 204 through the TUN runs while the checks below and the compile go on.
$egress = $null
if (-not $EgressChecked) { $egress = Start-Curl '--noproxy "*"' 20 }
# -InterfaceAlias filters in the query: Where-Object over every default route is far slower.
$route = Get-NetRoute -DestinationPrefix '0.0.0.0/0' -InterfaceAlias (Get-TunName $tunCfg) -ErrorAction SilentlyContinue
if (-not $route) { Fail 'default route not via Meta' }
if ($coreHost) {
    Log ('core: ' + $coreHost.name + ' (' + $coreHost.kind + ')')
    if ($coreHost.service) {
        $svc = Get-Service $coreHost.service -ErrorAction SilentlyContinue
        if (-not $svc -or $svc.Status -ne 'Running') { Fail ($coreHost.service + ' not Running') }
    }
    if (@($coreHost.allow).Count -eq 0) { Fail 'core-host.txt names no core program' }
    $core = @($coreHost.allow)[0]
    if (-not (Test-Path -LiteralPath $core)) { Fail ('core missing: ' + $core) }
    if (-not (Get-Process -Name $coreHost.coreproc -ErrorAction SilentlyContinue)) { Fail ($coreHost.name + ' core not running') }
} else {
    $svc = Get-Service clash_verge_service -ErrorAction SilentlyContinue
    if (-not $svc -or $svc.Status -ne 'Running') { Fail 'clash_verge_service not Running' }
    if (-not (Test-Path -LiteralPath $core)) { Fail 'service core missing' }
}
$listen = Get-NetTCPConnection -LocalPort $MixedPort -State Listen -ErrorAction SilentlyContinue
if (-not $listen) { Fail ('proxy port ' + $MixedPort + ' not listening') }
$src = Join-Path $PSScriptRoot 'wfp.cs'
if (-not (Test-Path -LiteralPath $src)) { Fail ('wfp.cs missing: ' + $src) }
try { if (-not ('ClashGuardWfp.Guard' -as [type])) { Add-Type -Path $src } } catch { Fail ('cannot compile wfp.cs: ' + $_) }
if ($egress) {
    $code = Wait-Curl $egress
    if ($code -notmatch '^(204|200)$') { Fail "TUN egress test failed $code" }
}
Log 'preflight OK'

# The programs that may go out directly: the Clash core and its service (same list as the
# old firewall rules). Only the files that exist are used.
$paths = @(
    $core,
    'C:\ProgramData\clash-verge-service\cores\verge-mihomo-alpha.exe',
    'C:\ProgramData\clash-verge-service\bin\clash-verge-service.exe',
    (Join-Path $ClashVergeDir 'verge-mihomo.exe'),
    (Join-Path $ClashVergeDir 'verge-mihomo-alpha.exe'),
    (Join-Path $ClashVergeDir 'resources\clash-verge-service.exe'),
    (Join-Path $ClashVergeDir 'clash-verge.exe')
)
if ($coreHost) { $paths = @($coreHost.allow) }
# Programs the user lets go out directly with the real IP (the tray's 直连程序), one full
# path per line. Kept in the admin-only guard dir: other programs cannot add themselves.
$directFile = Join-Path $guard 'direct-apps.txt'
$direct = @()
if (Test-Path -LiteralPath $directFile) {
    $direct = @(Get-Content -LiteralPath $directFile -Encoding UTF8 -ErrorAction SilentlyContinue | ForEach-Object { $_.Trim() } | Where-Object { $_ })
}
$origFile = Join-Path $guard 'firewall-original.json'
$allowFile = Join-Path $guard 'firewall-allow-original.json'

$applied = $false
try {
    $plan = [ClashGuardWfp.Guard]::MakePlan([string[]]$paths, (Get-TunName $tunCfg), [string[]]$direct)
    if ($plan.CorePaths.Count -eq 0) { throw 'no Clash core program found to permit' }
    Log ('plan: ' + $plan)
    foreach ($p in $plan.CorePaths) { Log ('  permit ' + $p) }
    foreach ($p in $plan.DirectPaths) { Log ('  permit (direct, set by the user) ' + $p) }
    if ($direct.Count -gt $plan.DirectPaths.Count) { Log ('  WARN: ' + ($direct.Count - $plan.DirectPaths.Count) + ' direct program(s) not found on disk, left out') }

    # One transaction: the filters are all there or none are.
    $applied = $true
    [ClashGuardWfp.Guard]::Apply($plan)
    $diff = [ClashGuardWfp.Guard]::Verify($plan)
    if ($diff) { throw ('filters not as planned: ' + $diff) }
    Log ('WFP filters in place: ' + [ClashGuardWfp.Guard]::Read())

    # The proxy still works, through the TUN and through the proxy port (both at once), and a connection
    # that gets around the TUN is refused by a filter.
    $p1 = Start-Curl '--noproxy "*"' 25
    $p2 = Start-Curl ('-x http://127.0.0.1:' + $MixedPort) 25
    $b = [ClashGuardWfp.Guard]::ProbeBypass(5000)
    # Meanwhile: is the old Windows Firewall kill switch (0.4 and earlier) here? Listing the
    # firewall rules takes about a second. It is replaced further down.
    $legacy = (Test-Path -LiteralPath $origFile) -or (Test-Path -LiteralPath $allowFile) -or
        (@(Get-NetFirewallRule -Group 'ClashGuard' -ErrorAction SilentlyContinue).Count -gt 0)
    if ($legacy) { Log 'old Windows Firewall kill switch found: it is replaced once the WFP filters hold' }
    $c1 = Wait-Curl $p1
    $c2 = Wait-Curl $p2
    if ($c1 -notmatch '^(204|200)$') { throw "post-block TUN egress failed $c1" }
    if ($c2 -notmatch '^(204|200)$') { throw "post-block proxy port $MixedPort egress failed $c2" }
    Log ('bypass probe: ' + $b)
    if (-not $b.StartsWith('blocked')) { throw ('a connection around the TUN was not blocked: ' + $b) }
    Log 'post-block egress OK'

    # Helper scripts into the admin-only guard dir. off.ps1 needs wfp.cs next to it.
    Copy-Item -LiteralPath $src -Destination (Join-Path $guard 'wfp.cs') -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'killswitch_watchdog.ps1') -Destination (Join-Path $guard 'watchdog.ps1') -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'killswitch_off.ps1') -Destination (Join-Path $guard 'off.ps1') -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'acceptance.ps1') -Destination (Join-Path $guard 'acceptance.ps1') -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'corehost.ps1') -Destination (Join-Path $guard 'corehost.ps1') -Force
    if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'restore.ps1')) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'restore.ps1') -Destination (Join-Path $guard 'restore.ps1') -Force
    }
    Log 'helper scripts copied'

    if ($legacy) {
        # The WFP filters hold, so Windows Firewall can go back to how it was before ClashGuard:
        # profiles, the outbound Allow rules and services the old kill switch turned off.
        & (Join-Path $guard 'off.ps1') -LegacyFirewallOnly
        if ($LASTEXITCODE -ne 0) { throw 'restoring the old Windows Firewall settings failed; see killswitch-off.log' }
        $b2 = [ClashGuardWfp.Guard]::ProbeBypass(5000)
        Log ('bypass probe with Windows Firewall restored: ' + $b2)
        if (-not $b2.StartsWith('blocked')) { throw ('a connection around the TUN was not blocked: ' + $b2) }
        Log 'old Windows Firewall kill switch replaced'
    }

    # Watchdog tasks: startup + every minute; a second independent repair task.
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Minutes 5) -MultipleInstances IgnoreNew
    $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument '-NoProfile -ExecutionPolicy Bypass -File "C:\Program Files\ClashGuard\watchdog.ps1"'
    $trigger1 = New-ScheduledTaskTrigger -AtStartup
    $trigger2 = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) -RepetitionInterval (New-TimeSpan -Minutes 1)
    $trigger3 = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(5) -RepetitionInterval (New-TimeSpan -Minutes 5)
    $principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    Register-ScheduledTask -TaskName 'ClashGuard' -Action $action -Trigger @($trigger1, $trigger2) -Principal $principal -Settings $settings -Description 'ClashGuard kill switch watchdog' -Force | Out-Null
    Register-ScheduledTask -TaskName 'ClashGuardRepair' -Action $action -Trigger @($trigger1, $trigger3) -Principal $principal -Settings $settings -Description 'ClashGuard independent repair task' -Force | Out-Null
    Log 'watchdog tasks registered'

    Remove-Item -LiteralPath (Join-Path $guard 'off.flag') -Force -ErrorAction SilentlyContinue
    # Turned on again: a pause from before is over.
    Remove-Item -LiteralPath (Join-Path $guard 'pause-until.txt') -Force -ErrorAction SilentlyContinue
    Log 'killswitch install OK'
} catch {
    Log ("FAIL: " + $_)
    if ($applied) {
        # Never leave a half-made kill switch: take it all off (the network stays usable).
        # This version's off script also undoes the old Windows Firewall kill switch.
        & (Join-Path $PSScriptRoot 'killswitch_off.ps1') *>> $log
    }
    exit 1
}
exit 0
