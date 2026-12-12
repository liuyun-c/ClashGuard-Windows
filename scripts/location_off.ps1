#Requires -RunAsAdministrator
<#
  Turns location off (the tray's turn-location-off button), so neither web pages nor Windows apps
  can learn where this PC is, whatever exit the proxy uses:
    - Windows: location access Deny for every app (HKLM ConsentStore\location Value=Deny, the same
      switch as Settings > Privacy > Location, which can still turn it back on; not the group
      policy, which would grey that switch out).
    - Chrome and Edge: machine policy DefaultGeolocationSetting=2, no site may ask for it.
    - Firefox: each profile of the user gets geo.enabled=false in user.js (browsers.ps1).
  The browsers apply it after they restart.

  Run elevated by the tray:
    location_off.ps1 -AppData C:\Users\x\AppData\Roaming
  -AppData is the signed-in user's AppData\Roaming (an elevated run may see an administrator's);
  Firefox's profiles are found there. -LogFile also appends the log lines to that file.

  The first run records the settings from before it in C:\Program Files\ExitLock\location-before.json
  (admin-only); a later run keeps that record, so it stays the real "before". restore.ps1 (restore
  the pre-install state) puts the browsers back from it, and uses the copy of browsers.ps1 this
  script leaves next to it. Windows' own switch is left to the user there.

  Exit codes: 0 done, 1 failed (FAIL line).
#>
param(
    [string]$AppData = $env:APPDATA,
    [string]$LogFile = ''
)
$ErrorActionPreference = 'Stop'
$guard = 'C:\Program Files\ExitLock'
$log = Join-Path $guard 'location.log'
$beforeFile = Join-Path $guard 'location-before.json'
$chromeKey = 'HKLM:\SOFTWARE\Policies\Google\Chrome'
$edgeKey = 'HKLM:\SOFTWARE\Policies\Microsoft\Edge'
$consentKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\location'
$policyName = 'DefaultGeolocationSetting'

function Log([string]$m) {
    Write-Host $m
    $line = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + ' ' + $m
    try { $line | Out-File -LiteralPath $log -Append -Encoding utf8 } catch { }
    if ($LogFile) {
        try { ('[' + (Get-Date -Format 'HH:mm:ss') + '] location: ' + $m) | Out-File -LiteralPath $LogFile -Append -Encoding utf8 } catch { }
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
function Format-RegValue($v) {
    if ($null -eq $v) { return 'absent' }
    return [string]$v
}
# Creates the key only when it is missing (New-Item -Force on a key that is there could replace it).
function New-RegKey([string]$Key) {
    if (-not (Test-Path -LiteralPath $Key)) { New-Item -Path $Key -Force | Out-Null }
}

try {
    New-Item -ItemType Directory -Path $guard -Force | Out-Null
    Log 'location off: start'
    $lib = Join-Path $PSScriptRoot 'browsers.ps1'
    if (-not (Test-Path -LiteralPath $lib)) { Fail ('browsers.ps1 missing next to this script: ' + $lib) }
    . $lib

    # a. The settings from before, recorded once, before anything changes.
    if (Test-Path -LiteralPath $beforeFile) {
        Log ('settings from before already recorded, kept: ' + $beforeFile)
    } else {
        $before = [ordered]@{
            recorded = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')
            appData  = $AppData
            chrome   = (Get-RegValue $chromeKey $policyName)
            edge     = (Get-RegValue $edgeKey $policyName)
            windows  = (Get-RegValue $consentKey 'Value')
        }
        [IO.File]::WriteAllText($beforeFile, ($before | ConvertTo-Json), (New-Object System.Text.UTF8Encoding($false)))
        Log ('settings from before recorded in ' + $beforeFile + ': Chrome ' + $policyName + '=' + (Format-RegValue $before.chrome) +
             ', Edge ' + $policyName + '=' + (Format-RegValue $before.edge) + ', Windows location=' + (Format-RegValue $before.windows))
    }
    # restore.ps1 runs from this admin-only folder: it takes the Firefox functions from here.
    Copy-Item -LiteralPath $lib -Destination (Join-Path $guard 'browsers.ps1') -Force

    # b. Windows: no app may use the location (Settings > Privacy > Location can turn it back on).
    New-RegKey $consentKey
    Set-ItemProperty -Path $consentKey -Name 'Value' -Value 'Deny' -Type String
    $now = Get-RegValue $consentKey 'Value'
    if ([string]$now -ne 'Deny') { Fail ('Windows location access is ' + (Format-RegValue $now) + ', not Deny') }
    Log 'Windows: location access Deny for every app'

    # c. Chrome and Edge: no site may ask for the location.
    foreach ($b in @(@{ Key = $chromeKey; Browser = 'Chrome' }, @{ Key = $edgeKey; Browser = 'Edge' })) {
        New-RegKey $b.Key
        Set-ItemProperty -Path $b.Key -Name $policyName -Value 2 -Type DWord
        $now = Get-RegValue $b.Key $policyName
        if ($null -eq $now -or [int]$now -ne 2) { Fail ($b.Browser + ' policy ' + $policyName + ' is ' + (Format-RegValue $now) + ', not 2') }
        Log ($b.Browser + ' policy ' + $policyName + '=2: no site may ask for the location (restart ' + $b.Browser + ' to apply)')
    }

    # d. Firefox: every profile of the user.
    $profiles = @(Get-FirefoxProfiles $AppData)
    if ($profiles.Count -eq 0) {
        Log 'Firefox: no profile found (not installed, or not used by this user)'
    }
    foreach ($dir in $profiles) {
        $name = Split-Path -Leaf $dir
        try { Set-FirefoxGeoOff $dir } catch { Fail ('Firefox profile ' + $name + ': ' + $_.Exception.Message) }
        if (-not (Test-FirefoxGeoOff $dir)) { Fail ('Firefox profile ' + $name + ': geo.enabled=false not in user.js') }
        Log ('Firefox profile ' + $name + ': user.js geo.enabled=false (restart Firefox to apply)')
    }

    Log 'location off: OK'
    exit 0
} catch {
    Log ('FAIL: ' + $_)
    exit 1
}
