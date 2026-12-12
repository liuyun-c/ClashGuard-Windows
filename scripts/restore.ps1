#Requires -RunAsAdministrator
param(
    [string]$V2rayNDir = 'C:\Program Files\v2rayN',
    [string]$ClashVergeDir = 'C:\Program Files\Clash Verge',
    [string]$BackupRoot = (Join-Path $env:USERPROFILE 'exitlock-backup\latest'),
    # The signed-in user's AppData\Roaming, for Firefox's profiles (optional: see the location step).
    [string]$UserAppData = '',
    # The release's scripts folder (the app passes it): its wfp.cs removes the WFP filters when the
    # guard dir has neither wfp.cs nor its DLL any more.
    [string]$ScriptsDir = ''
)
$ErrorActionPreference = 'Stop'
$log = 'C:\Program Files\ExitLock\restore.log'
# ExitLock's own core or another client's (core-host.txt, read by corehost.ps1 next to this
# script); $null: Clash Verge, put back from the backup as before.
$coreHost = $null
$hostScript = Join-Path $PSScriptRoot 'corehost.ps1'
if (Test-Path -LiteralPath $hostScript) { . $hostScript; $coreHost = Read-CoreHost }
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
$tunCfg = Join-Path $env:APPDATA 'io.github.clash-verge-rev.clash-verge-rev\clash-verge.yaml'
function Log($m) {
    $ts = Get-Date -Format 'yyyy-MM-dd HH:mm:ss'
    "$ts $m" | Out-File $log -Append -Encoding utf8
    Write-Host $m
}
function Fail($m) {
    Log "FAIL: $m"
    exit 1
}
# A value never set locally reads back as NotConfigured (Enabled=2, action=0), and
# Set-NetFirewallProfile rejects NotConfigured outside a GPO. Use what Windows
# enforces for it (firewall on, inbound Block, outbound Allow), both when setting
# and when comparing; otherwise a correct restore reads back as a mismatch.
function Resolve-FwProfile($p) {
    $en = [int]$p.Enabled; if ($en -eq 2) { $en = 1 }
    $in = [int]$p.DefaultInboundAction; if ($in -eq 0) { $in = 4 }
    $out = [int]$p.DefaultOutboundAction; if ($out -eq 0) { $out = 2 }
    [pscustomobject]@{ Name = [string]$p.Name; Enabled = $en; In = $in; Out = $out }
}
function Format-FwProfile($r) {
    $act = @{ 2 = 'Allow'; 4 = 'Block' }
    '' + [bool]$r.Enabled + '/' + $act[$r.Out] + '/' + $act[$r.In]
}
function Find-ExeDir([string]$exe, [string[]]$candidates) {
    $n = [IO.Path]::GetFileNameWithoutExtension($exe)
    $p = Get-Process -Name $n -ErrorAction SilentlyContinue | Where-Object { $_.Path } | Select-Object -First 1
    if ($p) { return (Split-Path -Parent $p.Path) }
    foreach ($c in $candidates) { if (Test-Path -LiteralPath (Join-Path $c $exe)) { return $c } }
    return ''
}
# Default 'latest' does not exist after deploy.ps1; use the first backup that
# deploy.ps1 recorded (the real pre-change state).
if (-not $PSBoundParameters.ContainsKey('BackupRoot') -and -not (Test-Path -LiteralPath $BackupRoot)) {
    $pointer = 'C:\Program Files\ExitLock\backup-path.txt'
    if (Test-Path -LiteralPath $pointer) {
        $p = (Get-Content -LiteralPath $pointer -Raw -Encoding UTF8).Trim()
        if ($p -and (Test-Path -LiteralPath $p)) { $BackupRoot = $p }
    }
}
if (-not (Test-Path -LiteralPath (Join-Path $V2rayNDir 'v2rayN.exe'))) {
    $d = Find-ExeDir 'v2rayN.exe' @(
        (Join-Path $env:ProgramFiles 'v2rayN'),
        (Join-Path $env:ProgramFiles 'v2rayN\v2rayN-windows-64'),
        (Join-Path $env:LOCALAPPDATA 'v2rayN'),
        'D:\Software\v2rayN',
        'D:\Software\v2rayN\v2rayN-windows-64'
    )
    if ($d) { $V2rayNDir = $d }
}
if (-not (Test-Path -LiteralPath (Join-Path $ClashVergeDir 'clash-verge.exe'))) {
    $d = Find-ExeDir 'clash-verge.exe' @(
        (Join-Path $env:ProgramFiles 'Clash Verge'),
        (Join-Path $env:LOCALAPPDATA 'Programs\Clash Verge'),
        'D:\Clash Verge'
    )
    if ($d) { $ClashVergeDir = $d }
}

New-Item -ItemType Directory -Path (Split-Path $log) -Force | Out-Null
Log 'restore start'
$v2rayDir = $V2rayNDir
$v2rayGui = Join-Path $v2rayDir 'guiConfigs'
$v2rayBin = Join-Path $v2rayDir 'binConfigs'
$vergeCfg = Join-Path $env:APPDATA 'io.github.clash-verge-rev.clash-verge-rev'
$backupRoot = $BackupRoot
$backupV2Gui = Join-Path $backupRoot 'v2rayN\guiConfigs'
$backupV2Bin = Join-Path $backupRoot 'v2rayN\binConfigs'
$backupVerge = Join-Path $backupRoot 'clash-verge\io.github.clash-verge-rev.clash-verge-rev'
$guardDir = 'C:\Program Files\ExitLock'
$origFile = Join-Path $guardDir 'firewall-original.json'
$allowFile = Join-Path $guardDir 'firewall-allow-original.json'
$hasV2 = Test-Path -LiteralPath (Join-Path $v2rayDir 'v2rayN.exe')

# Preflight: never change state before checking the backup and the binaries.
$required = @(
    (Join-Path $backupVerge 'verge.yaml')
)
if ($hasV2) {
    $required += @(
        (Join-Path $backupV2Gui 'guiNConfig.json'),
        (Join-Path $backupV2Gui 'guiNDB.db'),
        (Join-Path $backupV2Bin 'config.json')
    )
}
if ($coreHost) { $required = @() } # nothing of Clash Verge to put back
foreach ($f in $required) {
    if (-not (Test-Path -LiteralPath $f)) { Fail "missing backup file: $f" }
}
Log 'preflight OK'

# 0. Location (location_off.ps1, the tray's turn-location-off button): the browsers go back to the
#    settings recorded before it, Chrome's and Edge's policy and Firefox's user.js. Windows' own
#    location switch stays as it is (the user turns it back on in Settings > Privacy > Location).
#    Only warnings here: the network comes first. The record goes once everything is back.
$locFile = Join-Path $guardDir 'location-before.json'
if (Test-Path -LiteralPath $locFile) {
    $locOk = $true
    $locBefore = $null
    try { $locBefore = [IO.File]::ReadAllText($locFile) | ConvertFrom-Json } catch { $locOk = $false; Log ('WARN: location-before.json unreadable: ' + $_.Exception.Message) }
    if ($locBefore) {
        foreach ($b in @(
                @{ Key = 'HKLM:\SOFTWARE\Policies\Google\Chrome'; Browser = 'Chrome'; Value = $locBefore.chrome },
                @{ Key = 'HKLM:\SOFTWARE\Policies\Microsoft\Edge'; Browser = 'Edge'; Value = $locBefore.edge })) {
            try {
                if ($null -eq $b.Value) {
                    if ((Test-Path -LiteralPath $b.Key) -and $null -ne (Get-Item -LiteralPath $b.Key).GetValue('DefaultGeolocationSetting', $null)) {
                        Remove-ItemProperty -Path $b.Key -Name 'DefaultGeolocationSetting'
                    }
                    Log ($b.Browser + ' policy DefaultGeolocationSetting removed (it was not set before)')
                } else {
                    if (-not (Test-Path -LiteralPath $b.Key)) { New-Item -Path $b.Key -Force | Out-Null }
                    Set-ItemProperty -Path $b.Key -Name 'DefaultGeolocationSetting' -Value ([int]$b.Value) -Type DWord
                    Log ($b.Browser + ' policy DefaultGeolocationSetting=' + [int]$b.Value + ' again')
                }
            } catch { $locOk = $false; Log ('WARN: ' + $b.Browser + ' policy DefaultGeolocationSetting not put back: ' + $_.Exception.Message) }
        }
        # Firefox: the user whose profiles location_off.ps1 changed (recorded), and the signed-in
        # user's (this may run with an administrator's credentials).
        $locLib = Join-Path $PSScriptRoot 'browsers.ps1'
        if (Test-Path -LiteralPath $locLib) {
            try {
                . $locLib
                $locDirs = @()
                foreach ($a in @([string]$locBefore.appData, $UserAppData)) { if ($a) { $locDirs += $a } }
                if (Get-Command Get-SignedInUser -ErrorAction SilentlyContinue) {
                    $u = Get-SignedInUser
                    if ($u -and $u.AppData) { $locDirs += [string]$u.AppData }
                }
                if ($env:APPDATA) { $locDirs += $env:APPDATA }
                $locSeen = @{}
                foreach ($a in $locDirs) {
                    if ($locSeen.ContainsKey($a.ToLowerInvariant())) { continue }
                    $locSeen[$a.ToLowerInvariant()] = $true
                    foreach ($dir in @(Get-FirefoxProfiles $a)) {
                        try {
                            if (-not (Get-FirefoxJsWithoutGeo (Join-Path $dir 'user.js')).Found) { continue }
                            Remove-FirefoxGeoOff $dir
                            Log ('Firefox profile ' + (Split-Path -Leaf $dir) + ': ExitLock location block removed from user.js')
                        } catch { $locOk = $false; Log ('WARN: Firefox profile ' + (Split-Path -Leaf $dir) + ': ' + $_.Exception.Message) }
                    }
                }
            } catch { $locOk = $false; Log ('WARN: Firefox location settings not put back: ' + $_.Exception.Message) }
        } else {
            $locOk = $false
            Log ('WARN: Firefox location settings not put back: browsers.ps1 missing next to this script')
        }
    }
    Log 'Windows location access left as it is (Settings > Privacy > Location turns it back on)'
    if ($locOk) {
        Remove-Item -LiteralPath $locFile -Force -ErrorAction SilentlyContinue
        $locCopy = Join-Path $guardDir 'browsers.ps1'
        if (Test-Path -LiteralPath $locCopy) { Remove-Item -LiteralPath $locCopy -Force -ErrorAction SilentlyContinue }
        Log 'location settings from before put back; location-before.json removed'
    } else {
        Log 'WARN: location-before.json kept, so a later restore can try again'
    }
}

# 0b. QuicAllowed (Chrome and Edge; ExitLock sets 0 so pages do not wait for QUIC, whose UDP the
#     profile rejects, before they use TCP). Unlike the WebRTC policies (step 8 keeps them: they
#     guard against a leak of the real IP), QUIC off is only for speed under ExitLock's rules, so
#     the browsers go back to what they had before ExitLock. The first backup's state.json records
#     that (quicAllowed: the value, or null when it was not set). location-before.json says nothing
#     about QUIC. A backup made before that record existed says nothing either: then the value is
#     removed only when it is ExitLock's 0. A 0 the user had set before looks the same, but that is
#     rare, and leaving ExitLock's 0 behind on every such restore would be the worse error.
#     Only warnings here, as for the location above.
$quicBefore = $null
$quicStateFile = Join-Path $backupRoot 'state.json'
if (Test-Path -LiteralPath $quicStateFile) {
    try {
        $quicState = [IO.File]::ReadAllText($quicStateFile) | ConvertFrom-Json
        if ($quicState.PSObject.Properties['quicAllowed']) { $quicBefore = $quicState.quicAllowed }
    } catch { Log ('WARN: state.json unreadable (QuicAllowed is removed only when it is 0): ' + $_.Exception.Message) }
}
foreach ($q in @(
        @{ Key = 'HKLM:\SOFTWARE\Policies\Google\Chrome'; Browser = 'Chrome'; Field = 'chrome' },
        @{ Key = 'HKLM:\SOFTWARE\Policies\Microsoft\Edge'; Browser = 'Edge'; Field = 'edge' })) {
    try {
        $now = $null
        if (Test-Path -LiteralPath $q.Key) { $now = (Get-Item -LiteralPath $q.Key).GetValue('QuicAllowed', $null) }
        if ($null -ne $quicBefore) {
            $was = $quicBefore.($q.Field)
            if ($null -ne $was) {
                if ($null -eq $now -or [int]$now -ne [int]$was) {
                    if (-not (Test-Path -LiteralPath $q.Key)) { New-Item -Path $q.Key -Force | Out-Null }
                    Set-ItemProperty -Path $q.Key -Name 'QuicAllowed' -Value ([int]$was) -Type DWord
                }
                Log ($q.Browser + ' policy QuicAllowed=' + [int]$was + ' as before')
            } elseif ($null -ne $now) {
                Remove-ItemProperty -Path $q.Key -Name 'QuicAllowed'
                Log ($q.Browser + ' policy QuicAllowed removed (it was not set before)')
            }
        } elseif ($null -ne $now -and [string]$now -eq '0') {
            Remove-ItemProperty -Path $q.Key -Name 'QuicAllowed'
            Log ($q.Browser + ' policy QuicAllowed=0 removed (the backup has no record from before; 0 is what ExitLock sets)')
        }
    } catch { Log ('WARN: ' + $q.Browser + ' policy QuicAllowed not put back: ' + $_.Exception.Message) }
}

# 1. Stand down the watchdog (flag + process + tasks), but keep the allow rules
#    until the firewall profiles are restored and egress is verified.
New-Item -ItemType File -Path (Join-Path $guardDir 'off.flag') -Force | Out-Null
Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" -ErrorAction SilentlyContinue |
    Where-Object { $_.CommandLine -match 'ExitLock\\watchdog\.ps1' } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
Get-ScheduledTask -ErrorAction SilentlyContinue | Where-Object { $_.TaskName -match '^ExitLock' } | ForEach-Object {
    Stop-ScheduledTask -TaskName $_.TaskName -ErrorAction SilentlyContinue
    Unregister-ScheduledTask -TaskName $_.TaskName -Confirm:$false -ErrorAction SilentlyContinue
}
Log 'watchdog stopped'

# 2. Stop both clients (another client keeps running: it is the user's; ExitLock's own core stops
#    here, its task went above).
if ($coreHost) {
    if ($coreHost.kind -eq 'builtin') { Get-Process -Name $coreHost.coreproc -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue }
} else {
    Get-Process clash-verge, verge-mihomo -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Get-Process v2rayN, sing-box -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 3
}

# 3. Remove the WFP kill switch (ExitLock 0.5 and later), with the first of: wfp.cs in the
#    admin-only guard dir (this script runs elevated), next to this script, its DLL in the guard
#    dir (wfp-<hash>.dll), or the release's scripts\wfp.cs. With none of them, the filters could
#    still be in place: nothing more is removed (off.ps1 and the rest stay to rescue the network),
#    unless this is a kill switch of 0.4 or earlier, which never had any.
$wfpSrc = ''
foreach ($c in @((Join-Path $guardDir 'wfp.cs'), (Join-Path $PSScriptRoot 'wfp.cs'),
                 [string](@(Get-ChildItem -LiteralPath $guardDir -Filter 'wfp-*.dll' -ErrorAction SilentlyContinue | Where-Object { $_.Name -notmatch '\.tmp\.dll$' } |
                     Sort-Object LastWriteTime -Descending | ForEach-Object { $_.FullName }) | Select-Object -First 1),
                 $(if ($ScriptsDir) { Join-Path $ScriptsDir 'wfp.cs' } else { '' }))) {
    if ($c -and (Test-Path -LiteralPath $c)) { $wfpSrc = $c; break }
}
if ($wfpSrc) {
    try {
        if (-not ('ExitLockWfp.Guard' -as [type])) {
            if ($wfpSrc -like '*.dll') { [void][Reflection.Assembly]::LoadFrom($wfpSrc) } else { Add-Type -Path $wfpSrc }
        }
        Log ('WFP code from ' + $wfpSrc)
        $n = [ExitLockWfp.Guard]::Remove()
        $ws = [ExitLockWfp.Guard]::Read()
        Log ('WFP filters removed: ' + $n + '; now ' + $ws)
        # The watchdog turned the engine's drop event collection on (for 记录): back off.
        $neOn = Join-Path $guardDir 'netevents-on.txt'
        if (Test-Path -LiteralPath $neOn) {
            try { [ExitLockWfp.Guard]::SetNetEvents($false); Remove-Item -LiteralPath $neOn -Force; Log 'WFP drop event collection turned off again' }
            catch { Log ('WFP drop event collection left on: ' + $_.Exception.Message) }
        }
    } catch { Fail ('could not remove the WFP filters: ' + $_) }
    if (-not $ws.Known -or $ws.SubLayer -or $ws.Filters -gt 0 -or $ws.BootFilters -gt 0) { Fail ('WFP filters still present: ' + $ws) }
} elseif ((Test-Path -LiteralPath $origFile) -or (Test-Path -LiteralPath $allowFile) -or (@(Get-NetFirewallRule -Group 'ClashGuard' -ErrorAction SilentlyContinue).Count -gt 0)) {
    Log 'no wfp.cs: the old Windows Firewall kill switch (0.4 and earlier) has no WFP filters'
} else {
    Fail ('wfp.cs not found (guard dir, wfp-*.dll, ' + $(if ($ScriptsDir) { $ScriptsDir } else { 'no release scripts folder given' }) +
        '): the WFP filters could not be removed, so the helper scripts stay. Run restore.ps1 from the release''s scripts folder, or off.ps1')
}

# ExitLock's own core or another client's: nothing of Clash Verge or v2rayN to put back. The
# helpers and the choice of core go; ExitLock's core program too (its profile stays).
if ($coreHost) {
    foreach ($f in 'off.ps1', 'watchdog.ps1', 'install.ps1', 'wfp.cs', 'direct-apps.txt', 'pause-until.txt', 'core-host.txt', 'corehost.ps1', 'plan-good.txt', 'verge-seen.txt', 'verge-uninstalled.txt', 'verge-core-conflict.txt') {
        $p = Join-Path $guardDir $f
        if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Force -ErrorAction SilentlyContinue }
    }
    Get-ChildItem -LiteralPath $guardDir -Filter 'wfp-*.dll' -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
    Log 'helpers and core-host.txt removed'
    # Clash Verge's service starts at boot again, if choosing this core stopped that.
    if (Get-Command Restore-VergeServiceStart -ErrorAction SilentlyContinue) { $m = Restore-VergeServiceStart; if ($m) { Log $m } }
    # And its start at login, in the signed-in user's Run key (this may run with an
    # administrator's credentials). With ExitLock's own core, which stopped Clash Verge, its
    # service and window come back now; another client keeps running, so Clash Verge waits for
    # the next boot and sign-in next to it, as before ExitLock.
    $hadAutostart = $false
    if (Get-Command Restore-VergeAutostart -ErrorAction SilentlyContinue) {
        $hadAutostart = Test-Path -LiteralPath $VergeAutostartFile
        $u = Get-SignedInUser
        $sid = if ($u) { $u.Sid } else { '' }
        $ad = if ($u -and $u.AppData) { $u.AppData } else { $env:APPDATA }
        foreach ($l in (Restore-VergeAutostart $sid $ad)) { Log $l }
    }
    if ($coreHost.kind -eq 'builtin') {
        $svc = Get-Service -Name 'clash_verge_service' -ErrorAction SilentlyContinue
        if ($svc -and [string]$svc.Status -eq 'Stopped' -and [string]$svc.StartType -match '^Auto') {
            try { Start-Service -Name 'clash_verge_service' -ErrorAction Stop; Log 'Clash Verge service started' }
            catch { Log ('WARN: Clash Verge service not started: ' + $_.Exception.Message) }
        }
        $vexe = Join-Path $ClashVergeDir 'clash-verge.exe'
        if ($hadAutostart -and (Test-Path -LiteralPath $vexe) -and -not (Get-Process -Name 'clash-verge' -ErrorAction SilentlyContinue)) {
            # Through Explorer: as the signed-in user, not elevated.
            Start-Process explorer.exe -ArgumentList $vexe
            Log 'Clash Verge started'
        }
    }
    if ($coreHost.kind -eq 'builtin') {
        Remove-Item -LiteralPath (Join-Path $guardDir 'core') -Recurse -Force -ErrorAction SilentlyContinue
        Log 'ExitLock core removed; its profile stays in C:\ProgramData\ExitLock\core'
    } else {
        Log ($coreHost.name + ' left as it is')
    }
    Log 'restore OK'
    exit 0
}

# 3a. The old Windows Firewall kill switch (ExitLock 0.4 and earlier), if this machine still
#     has it: restore the firewall from the recorded snapshot (or the known baseline). A WFP
#     install never changed Windows Firewall, so it is left alone.
$legacy = (Test-Path -LiteralPath $origFile) -or (Test-Path -LiteralPath $allowFile) -or
    (@(Get-NetFirewallRule -Group 'ClashGuard' -ErrorAction SilentlyContinue).Count -gt 0)
if ($legacy) {
    $orig = $null
    if (Test-Path -LiteralPath $origFile) {
        try { $orig = Get-Content -LiteralPath $origFile -Raw -Encoding UTF8 | ConvertFrom-Json } catch { $orig = $null }
    }
    if ($orig) {
        $want = @($orig | ForEach-Object { Resolve-FwProfile $_ })
        foreach ($w in $want) {
            Set-NetFirewallProfile -Profile $w.Name -Enabled $w.Enabled -DefaultOutboundAction $w.Out -DefaultInboundAction $w.In -ErrorAction Stop
        }
    } else {
        Set-NetFirewallProfile -Profile Domain, Private, Public -Enabled False -DefaultOutboundAction Allow -ErrorAction Stop
    }
    $allowNames = @()
    if (Test-Path -LiteralPath $allowFile) {
        try { $allowNames = @(Get-Content -LiteralPath $allowFile -Raw -Encoding UTF8 | ConvertFrom-Json) } catch { $allowNames = @() }
    }
    foreach ($n in $allowNames) { if ($n) { Set-NetFirewallRule -Name $n -Enabled True -ErrorAction SilentlyContinue } }
    $svcFile = Join-Path $guardDir 'firewall-services-original.json'
    if (Test-Path -LiteralPath $svcFile) {
        try {
            # Assign first: in PS 5.1, @(... | ConvertFrom-Json) wraps the whole array as ONE item.
            $svcs = Get-Content -LiteralPath $svcFile -Raw -Encoding UTF8 | ConvertFrom-Json
            foreach ($s in @($svcs)) {
                if (([int]$s.Status -eq 4 -or [string]$s.Status -eq 'Running') -and (Get-Service -Name $s.Name -ErrorAction SilentlyContinue)) {
                    Start-Service -Name $s.Name -ErrorAction SilentlyContinue
                }
            }
            Log 'dynamic-allow services restored'
        } catch { Log 'WARN: could not restore dynamic-allow services' }
    }
    foreach ($p in Get-NetFirewallProfile) {
        if ($orig) {
            $w = $want | Where-Object { $_.Name -eq $p.Name }
            if ($w) {
                $a = Resolve-FwProfile $p
                if ($a.Enabled -ne $w.Enabled -or $a.Out -ne $w.Out -or $a.In -ne $w.In) {
                    Fail ("firewall profile " + $p.Name + " did not restore: is " + (Format-FwProfile $a) + ", want " + (Format-FwProfile $w) + " (Enabled/Outbound/Inbound)")
                }
            }
        } elseif ([string]$p.Enabled -ne 'False' -or [string]$p.DefaultOutboundAction -ne 'Allow') {
            Fail ("firewall profile " + $p.Name + " baseline not applied")
        }
    }
    Log 'firewall restored'

    # 3b. Verify egress while the guard rules are still present (they are inert once Allow).
    $probe = if ($hasV2) { 'https://www.google.com/generate_204' } else { 'https://www.baidu.com' }
    $early = & "$env:SystemRoot\System32\curl.exe" --noproxy '*' -s -o NUL -w '%{http_code}' --max-time 20 $probe
    Log "early_egress=$early"
    $earlyOk = if ($hasV2) { $early -match '^(204|200)$' } else { $early -match '^(200|204|301|302)$' }
    if (-not $earlyOk) {
        Set-NetFirewallProfile -Profile Domain, Private, Public -Enabled False -DefaultOutboundAction Allow -ErrorAction SilentlyContinue
        Log 'FAIL: egress failed; opening baseline and keeping guard rules'
        exit 1
    }
} else {
    Log 'Windows Firewall left alone (no old firewall kill switch here)'
}

# 3c. Only now remove the guard rules and helper scripts.
Get-NetFirewallRule -Group 'ClashGuard' -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue
foreach ($f in 'off.ps1', 'watchdog.ps1', 'install.ps1', 'wfp.cs', 'direct-apps.txt', 'pause-until.txt', 'plan-good.txt', 'verge-seen.txt', 'verge-uninstalled.txt', 'verge-core-conflict.txt') {
    $p = Join-Path $guardDir $f
    if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Force -ErrorAction SilentlyContinue }
}
Get-ChildItem -LiteralPath $guardDir -Filter 'wfp-*.dll' -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
Log 'guard rules/helpers removed'

if ($hasV2) {
# 4. Stop/uninstall the Clash Verge service mode.
$svc = Get-Service -Name 'clash_verge_service' -ErrorAction SilentlyContinue
if ($svc) {
    Stop-Service -Name $svc.Name -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 2
    Log "stopped service $($svc.Name)"
}
$uninstaller = Join-Path $ClashVergeDir 'resources\clash-verge-service-uninstall.exe'
if (Test-Path -LiteralPath $uninstaller) {
    $p = Start-Process -FilePath $uninstaller -ArgumentList '/S' -PassThru -ErrorAction SilentlyContinue
    if ($p) { $null = $p.WaitForExit(30000) }
    Log 'service uninstaller invoked'
} else {
    Log 'WARN: service uninstaller not found'
}

# 5. Disable leftover TUN adapters.
Get-NetAdapter -ErrorAction SilentlyContinue |
    Where-Object {
        $_.Name -match '^(singbox_tun|Mihomo|Meta)' -or
        $_.InterfaceDescription -match 'wintun|sing-tun|Mihomo'
    } |
    ForEach-Object {
        Log "disable adapter $($_.Name)"
        Disable-NetAdapter -Name $_.Name -Confirm:$false -ErrorAction SilentlyContinue
    }
Start-Sleep -Seconds 2
} else {
    Log 'v2rayN not present; keeping Clash Verge service mode'
}

# 6. Restore configs by copying over the live dirs (no destructive delete).
New-Item -ItemType Directory -Path $vergeCfg -Force | Out-Null
if ($hasV2) {
    New-Item -ItemType Directory -Path $v2rayGui, $v2rayBin -Force | Out-Null
    Copy-Item -Path (Join-Path $backupV2Gui '*') -Destination $v2rayGui -Recurse -Force -ErrorAction Stop
    Copy-Item -Path (Join-Path $backupV2Bin '*') -Destination $v2rayBin -Recurse -Force -ErrorAction Stop
}
Get-ChildItem -Path $backupVerge -Force | Copy-Item -Destination $vergeCfg -Recurse -Force -ErrorAction Stop
Log 'configs restored'

if ($hasV2) {
# 7. Force v2rayN loopback-only before it starts.
$guiCfg = Join-Path $v2rayGui 'guiNConfig.json'
try {
    $json = Get-Content -LiteralPath $guiCfg -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($json.Inbound -and $json.Inbound.Count -gt 0) {
        $json.Inbound[0].AllowLANConn = $false
        $text = $json | ConvertTo-Json -Depth 100
        [System.IO.File]::WriteAllText($guiCfg, $text, (New-Object System.Text.UTF8Encoding($false)))
        Log 'v2rayN guiNConfig AllowLANConn=false'
    }
} catch {
    Fail "could not edit guiNConfig: $($_.Exception.Message)"
}
$binCfg = Join-Path $v2rayBin 'config.json'
if (Test-Path -LiteralPath $binCfg) {
    try {
        $bj = Get-Content -LiteralPath $binCfg -Raw -Encoding UTF8 | ConvertFrom-Json
        $changed = $false
        foreach ($inb in @($bj.inbounds)) {
            if ($null -ne $inb.listen) { $inb.listen = '127.0.0.1'; $changed = $true }
        }
        if ($changed) {
            $text = $bj | ConvertTo-Json -Depth 100
            [System.IO.File]::WriteAllText($binCfg, $text, (New-Object System.Text.UTF8Encoding($false)))
            Log 'v2rayN binConfigs inbounds listen=127.0.0.1'
        } else {
            Log 'WARN: no inbound listen found in binConfigs'
        }
    } catch {
        Fail "could not edit binConfigs config.json: $($_.Exception.Message)"
    }
}
}

# 8. Keep the Chrome and Edge WebRTC policies (no UDP outside the proxy). The keys are made only
#    when missing: New-Item -Force on a key that is there deletes and recreates it, with every
#    other policy in it (the location setting put back above too).
if (-not (Test-Path -LiteralPath 'HKLM:\SOFTWARE\Policies\Google\Chrome')) { New-Item -Path 'HKLM:\SOFTWARE\Policies\Google\Chrome' -Force | Out-Null }
Set-ItemProperty -Path 'HKLM:\SOFTWARE\Policies\Google\Chrome' -Name 'WebRtcIPHandling' -Value 'disable_non_proxied_udp'
if (-not (Test-Path -LiteralPath 'HKLM:\SOFTWARE\Policies\Microsoft\Edge')) { New-Item -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Edge' -Force | Out-Null }
Set-ItemProperty -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Edge' -Name 'WebRtcLocalhostIpHandling' -Value 'disable_non_proxied_udp' -Type String

# 9. System proxy OFF and clear stale values before starting v2rayN.
$is = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings'
Set-ItemProperty -Path $is -Name ProxyEnable -Value 0
Set-ItemProperty -Path $is -Name ProxyServer -Value ''
Set-ItemProperty -Path $is -Name AutoConfigURL -Value ''
netsh winhttp reset proxy | Out-Null

if (-not $hasV2) {
    Log 'v2rayN not present; starting Clash Verge'
    Start-Process explorer.exe -ArgumentList (Join-Path $ClashVergeDir 'clash-verge.exe')
    $ok = $false
    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Seconds 2
        $meta = Get-NetAdapter -Name (Get-TunName $tunCfg) -ErrorAction SilentlyContinue
        if (-not $meta -or $meta.Status -ne 'Up') { continue }
        $code = & "$env:SystemRoot\System32\curl.exe" --noproxy '*' -s -o NUL -w '%{http_code}' --max-time 20 https://www.google.com/generate_204
        if ($code -match '^(204|200)$') { $ok = $true; break }
    }
    if (-not $ok) { Fail 'Clash Verge did not come up with 204' }
    Log 'restore OK'
    exit 0
}

# 10. Start v2rayN and wait for 10808.
$portOk = $false
for ($attempt = 1; $attempt -le 2; $attempt++) {
    Get-Process v2rayN, sing-box -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 2
    Start-Process -FilePath (Join-Path $v2rayDir 'v2rayN.exe') -WorkingDirectory $v2rayDir
    for ($i = 0; $i -lt 45; $i++) {
        Start-Sleep -Seconds 2
        try {
            $c = New-Object Net.Sockets.TcpClient
            $c.Connect('127.0.0.1', 10808)
            $c.Close()
            $portOk = $true
            break
        } catch { }
    }
    if ($portOk) { break }
    Log "port 10808 not ready on attempt $attempt"
}
if (-not $portOk) {
    Set-ItemProperty -Path $is -Name ProxyEnable -Value 0
    Fail 'v2rayN 10808 not listening; system proxy left OFF'
}

# 11. Fail unless 10808 is loopback-only.
$listen = Get-NetTCPConnection -LocalPort 10808 -State Listen -ErrorAction SilentlyContinue
if (-not $listen) {
    Set-ItemProperty -Path $is -Name ProxyEnable -Value 0
    Fail '10808 not listening'
}
$addrs = ($listen.LocalAddress | Sort-Object -Unique) -join ','
Log "10808 listen=$addrs"
$bad = @($listen.LocalAddress | Where-Object { $_ -notmatch '^127\.' -and $_ -ne '::1' })
if ($bad.Count -gt 0) {
    Get-Process v2rayN, sing-box -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Set-ItemProperty -Path $is -Name ProxyEnable -Value 0
    Fail ("10808 not loopback-only: " + ($bad -join ',') + "; v2rayN stopped, system proxy left OFF")
}

# 12. Set the system proxy and test through it.
Set-ItemProperty -Path $is -Name ProxyEnable -Value 1
Set-ItemProperty -Path $is -Name ProxyServer -Value '127.0.0.1:10808'
$code = & curl.exe -x http://127.0.0.1:10808 -s -o NUL -w '%{http_code}' --max-time 25 https://www.google.com/generate_204
Log "google_http=$code"
if ($code -notmatch '^(204|200)$') {
    Set-ItemProperty -Path $is -Name ProxyEnable -Value 0
    Fail "proxy test failed code=$code; system proxy left OFF"
}

Log 'restore OK'
exit 0
