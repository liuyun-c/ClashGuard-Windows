#Requires -RunAsAdministrator
<#
  Puts the browsers' WebRTC and secure DNS settings in place again (the tray's fix-browser-settings
  button under the WebRTC row), without turning protection off and on: the browser step of
  deploy.ps1 alone, the same functions (browsers.ps1, Set-BrowserWebRtc):
    - Chrome and Edge: machine policies WebRtcIPHandling / WebRtcLocalhostIpHandling =
      disable_non_proxied_udp, DnsOverHttpsMode=off, and QuicAllowed=0 (DWORD: no QUIC, whose
      UDP the profile rejects, so pages do not wait for it to fail before using TCP).
    - Firefox: each profile of the user gets ExitLock's block in user.js (relay_only, trr.mode=5);
      the rest of the file is kept.
  The browsers apply it after they restart. The install's backup already holds the settings from
  before ExitLock, so restoring the pre-install state puts them back as before.

  Run elevated by the tray:
    browsers_fix.ps1 -AppData C:\Users\x\AppData\Roaming
  -AppData is the signed-in user's AppData\Roaming (an elevated run may see an administrator's);
  Firefox's profiles are found there. -LogFile also appends the log lines to that file.

  Exit codes: 0 done, 1 failed (FAIL line).
#>
param(
    [string]$AppData = $env:APPDATA,
    [string]$LogFile = ''
)
$ErrorActionPreference = 'Stop'
$guard = 'C:\Program Files\ExitLock'
$log = Join-Path $guard 'browsers.log'
$wanted = 'disable_non_proxied_udp'

function Log([string]$m) {
    Write-Host $m
    $line = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + ' ' + $m
    try { $line | Out-File -LiteralPath $log -Append -Encoding utf8 } catch { }
    if ($LogFile) {
        try { ('[' + (Get-Date -Format 'HH:mm:ss') + '] browsers: ' + $m) | Out-File -LiteralPath $LogFile -Append -Encoding utf8 } catch { }
    }
}
function Fail([string]$m) {
    Log ('FAIL: ' + $m)
    exit 1
}
# A registry value, or $null when the key or the value is not there.
function Get-RegValue([string]$Key, [string]$Name) {
    if (-not (Test-Path -LiteralPath $Key)) { return $null }
    return (Get-Item -LiteralPath $Key).GetValue($Name, $null)
}

try {
    New-Item -ItemType Directory -Path $guard -Force | Out-Null
    Log 'browser settings: start'
    $lib = Join-Path $PSScriptRoot 'browsers.ps1'
    if (-not (Test-Path -LiteralPath $lib)) { Fail ('browsers.ps1 missing next to this script: ' + $lib) }
    . $lib

    # a. The same step as turning protection on (deploy.ps1 2b).
    $warn = 0
    foreach ($line in (Set-BrowserWebRtc $AppData)) {
        Log $line
        if ([string]$line -like 'WARN:*') { $warn++ }
    }

    # b. Read back: Chrome and Edge.
    foreach ($p in @(
            @{ Key = 'HKLM:\SOFTWARE\Policies\Google\Chrome'; Name = 'WebRtcIPHandling'; Browser = 'Chrome' },
            @{ Key = 'HKLM:\SOFTWARE\Policies\Microsoft\Edge'; Name = 'WebRtcLocalhostIpHandling'; Browser = 'Edge' })) {
        $now = Get-RegValue $p.Key $p.Name
        if ([string]$now -ne $wanted) { Fail ($p.Browser + ' policy ' + $p.Name + ' is ' + [string]$now + ', not ' + $wanted) }
        $doh = Get-RegValue $p.Key 'DnsOverHttpsMode'
        if ([string]$doh -ne 'off') { Fail ($p.Browser + ' policy DnsOverHttpsMode is ' + [string]$doh + ', not off') }
        $quic = Get-RegValue $p.Key 'QuicAllowed'
        if ($null -eq $quic -or [string]$quic -ne '0') { Fail ($p.Browser + ' policy QuicAllowed is ' + [string]$quic + ', not 0') }
    }
    Log 'Chrome and Edge: policies read back as set'

    # c. Read back: every Firefox profile of the user.
    $profiles = @(Get-FirefoxProfiles $AppData)
    foreach ($dir in $profiles) {
        $name = Split-Path -Leaf $dir
        if (-not (Test-FirefoxRelayOnly $dir)) { Fail ('Firefox profile ' + $name + ': relay_only not in user.js') }
    }
    if ($profiles.Count -gt 0) { Log ('Firefox: ' + $profiles.Count + ' profile(s) read back as set') }
    if ($warn -gt 0) { Fail ([string]$warn + ' Firefox profile(s) could not be changed (see the WARN lines)') }

    Log 'browser settings: OK (restart the browsers to apply)'
    exit 0
} catch {
    Log ('FAIL: ' + $_)
    exit 1
}
