# Only defines functions. deploy.ps1 dot-sources it to set the browsers' WebRTC settings,
# acceptance.ps1 (test 12) to check them.
#
# Chrome and Edge take a machine policy: WebRTC sends no UDP outside a proxy
# (disable_non_proxied_udp), so a web page never learns an address a STUN server saw.
# Firefox has no enterprise policy for WebRTC, so each Firefox profile of the user gets a
# line in user.js, which Firefox reads at every start: WebRTC uses relay (TURN) servers
# only, and a page again sees no address a STUN server reported.
#
# The browsers' own secure DNS (DNS over HTTPS) is turned off the same way (Chrome and Edge:
# DnsOverHttpsMode=off; Firefox: network.trr.mode=5). Names then go to Windows, so the core's
# fake-ip sees every domain and the domain rules (Claude / ChatGPT / Gemini, saving, domestic
# DIRECT) apply; with a browser's own DoH it would only see addresses. The lookups still leave
# encrypted: the core resolves overseas names over DoH through the exit.
#
# Chrome and Edge also get QuicAllowed=0 (DWORD): QUIC (HTTP/3) is UDP, and the profile rejects
# overseas UDP, so with QUIC on the browsers first try it, wait for it to fail, and only then fall
# back to TCP, which makes pages slow to open. With the policy they use TCP from the start.
# Firefox is left as it is (no machine policy here; it falls back the same way).
#
# Location (location_off.ps1, the tray's turn-location-off button; restore.ps1 takes it back): Firefox
# gets a second block of its own in user.js, geo.enabled=false, so no site can ask it for the
# location. Its markers differ from the WebRTC block's, so each function leaves the other block alone.

$script:FirefoxBegin = '// ExitLock begin: WebRTC through relay servers only, so a page cannot learn the real IP; DNS through Windows (the proxy)'
$script:FirefoxPref = 'user_pref("media.peerconnection.ice.relay_only", true);'
$script:FirefoxTrrPref = 'user_pref("network.trr.mode", 5);'
$script:FirefoxEnd = '// ExitLock end'
# Must not start with '// ExitLock begin' or '// ExitLock end': Set-FirefoxRelayOnly removes those.
$script:FirefoxGeoBegin = '// ExitLock location begin: sites cannot ask Firefox for the location'
$script:FirefoxGeoPref = 'user_pref("geo.enabled", false);'
$script:FirefoxGeoEnd = '// ExitLock location end'

# The folders of every Firefox profile listed in profiles.ini (Path= is relative to the
# Firefox folder when IsRelative=1). Only folders that exist.
function Get-FirefoxProfiles([string]$AppData) {
    if (-not $AppData) { return @() }
    $base = Join-Path $AppData 'Mozilla\Firefox'
    $ini = Join-Path $base 'profiles.ini'
    if (-not (Test-Path -LiteralPath $ini)) { return @() }
    $found = New-Object System.Collections.Generic.List[string]
    $path = $null
    $relative = $true
    # Firefox writes profiles.ini in UTF-8; Windows PowerShell would read it as the ANSI code page.
    $lines = @(Get-Content -LiteralPath $ini -Encoding UTF8 -ErrorAction SilentlyContinue) + '['
    foreach ($line in $lines) {
        if ($line -match '^\s*\[') {
            if ($path) {
                $dir = if ($relative) { Join-Path $base ($path -replace '/', '\') } else { $path -replace '/', '\' }
                if ((Test-Path -LiteralPath $dir -PathType Container) -and -not $found.Contains($dir)) { $found.Add($dir) }
            }
            $path = $null
            $relative = $true
        } elseif ($line -match '^\s*Path\s*=\s*(.+?)\s*$') {
            $path = $Matches[1]
        } elseif ($line -match '^\s*IsRelative\s*=\s*0') {
            $relative = $false
        }
    }
    return @($found)
}

function Test-FirefoxRelayOnly([string]$ProfileDir) {
    $userJs = Join-Path $ProfileDir 'user.js'
    if (-not (Test-Path -LiteralPath $userJs)) { return $false }
    $text = [System.IO.File]::ReadAllText($userJs)
    return $text -match 'user_pref\(\s*"media\.peerconnection\.ice\.relay_only"\s*,\s*true\s*\)'
}

# Puts ExitLock's block at the end of the profile's user.js (replacing an older one), and
# keeps whatever else is in the file.
function Set-FirefoxRelayOnly([string]$ProfileDir) {
    $userJs = Join-Path $ProfileDir 'user.js'
    $old = if (Test-Path -LiteralPath $userJs) { [System.IO.File]::ReadAllText($userJs) } else { '' }
    $kept = New-Object System.Collections.Generic.List[string]
    $inside = $false
    foreach ($line in ($old -split "`r?`n")) {
        # Also the block from when this program was called ClashGuard (0.12 and earlier).
        if ($line.StartsWith('// ExitLock begin') -or $line.StartsWith('// ClashGuard begin')) {
            # (and the empty line put before it, so blocks written in turn do not pile up empty lines)
            if ($kept.Count -gt 0 -and $kept[$kept.Count - 1].Trim() -eq '') { $kept.RemoveAt($kept.Count - 1) }
            $inside = $true
            continue
        }
        if ($inside) { if ($line.StartsWith($script:FirefoxEnd) -or $line.StartsWith('// ClashGuard end')) { $inside = $false }; continue }
        $kept.Add($line)
    }
    while ($kept.Count -gt 0 -and $kept[$kept.Count - 1].Trim() -eq '') { $kept.RemoveAt($kept.Count - 1) }
    if ($kept.Count -gt 0) { $kept.Add('') }
    $kept.Add($script:FirefoxBegin)
    $kept.Add($script:FirefoxPref)
    $kept.Add($script:FirefoxTrrPref)
    $kept.Add($script:FirefoxEnd)
    [System.IO.File]::WriteAllText($userJs, (($kept -join "`r`n") + "`r`n"), (New-Object System.Text.UTF8Encoding($false)))
}

function Test-FirefoxGeoOff([string]$ProfileDir) {
    $userJs = Join-Path $ProfileDir 'user.js'
    if (-not (Test-Path -LiteralPath $userJs)) { return $false }
    $text = [System.IO.File]::ReadAllText($userJs)
    return $text -match 'user_pref\(\s*"geo\.enabled"\s*,\s*false\s*\)'
}

# The lines of user.js without ExitLock's location block (and the empty line put before it);
# Found: whether there was one. Every other line stays, the WebRTC block too.
function Get-FirefoxJsWithoutGeo([string]$UserJs) {
    $old = if (Test-Path -LiteralPath $UserJs) { [System.IO.File]::ReadAllText($UserJs) } else { '' }
    $kept = New-Object System.Collections.Generic.List[string]
    $inside = $false
    $found = $false
    foreach ($line in ($old -split "`r?`n")) {
        if ($line.StartsWith('// ExitLock location begin')) {
            if ($kept.Count -gt 0 -and $kept[$kept.Count - 1].Trim() -eq '') { $kept.RemoveAt($kept.Count - 1) }
            $inside = $true
            $found = $true
            continue
        }
        if ($inside) { if ($line.StartsWith($script:FirefoxGeoEnd)) { $inside = $false }; continue }
        $kept.Add($line)
    }
    while ($kept.Count -gt 0 -and $kept[$kept.Count - 1].Trim() -eq '') { $kept.RemoveAt($kept.Count - 1) }
    return @{ Lines = $kept; Found = $found }
}

# Puts ExitLock's location block at the end of the profile's user.js (replacing an older one), and
# keeps whatever else is in the file. Same encoding as Set-FirefoxRelayOnly: UTF-8 without BOM, CRLF.
function Set-FirefoxGeoOff([string]$ProfileDir) {
    $userJs = Join-Path $ProfileDir 'user.js'
    $kept = (Get-FirefoxJsWithoutGeo $userJs).Lines
    if ($kept.Count -gt 0) { $kept.Add('') }
    $kept.Add($script:FirefoxGeoBegin)
    $kept.Add($script:FirefoxGeoPref)
    $kept.Add($script:FirefoxGeoEnd)
    [System.IO.File]::WriteAllText($userJs, (($kept -join "`r`n") + "`r`n"), (New-Object System.Text.UTF8Encoding($false)))
}

# Takes only ExitLock's location block out of the profile's user.js; a file without one is not touched.
function Remove-FirefoxGeoOff([string]$ProfileDir) {
    $userJs = Join-Path $ProfileDir 'user.js'
    if (-not (Test-Path -LiteralPath $userJs)) { return }
    $r = Get-FirefoxJsWithoutGeo $userJs
    if (-not $r.Found) { return }
    $text = if ($r.Lines.Count -gt 0) { ($r.Lines -join "`r`n") + "`r`n" } else { '' }
    [System.IO.File]::WriteAllText($userJs, $text, (New-Object System.Text.UTF8Encoding($false)))
}

# Sets all three; returns one line per browser for the log. Chrome and Edge need admin.
# Chrome and Edge: WebRTC, DnsOverHttpsMode and QuicAllowed policies; Firefox: user.js.
function Set-BrowserWebRtc([string]$AppData) {
    $out = @()
    foreach ($p in @(
            @{ Key = 'HKLM:\SOFTWARE\Policies\Google\Chrome'; Name = 'WebRtcIPHandling'; Browser = 'Chrome' },
            @{ Key = 'HKLM:\SOFTWARE\Policies\Microsoft\Edge'; Name = 'WebRtcLocalhostIpHandling'; Browser = 'Edge' })) {
        # Only when missing: New-Item -Force on a key that is there deletes and recreates it, with
        # every other policy in it (DefaultGeolocationSetting from location_off.ps1 too).
        if (-not (Test-Path -LiteralPath $p.Key)) { New-Item -Path $p.Key -Force | Out-Null }
        Set-ItemProperty -Path $p.Key -Name $p.Name -Value 'disable_non_proxied_udp' -Type String
        Set-ItemProperty -Path $p.Key -Name 'DnsOverHttpsMode' -Value 'off' -Type String
        Set-ItemProperty -Path $p.Key -Name 'QuicAllowed' -Value 0 -Type DWord
        $out += ($p.Browser + ' policy ' + $p.Name + '=disable_non_proxied_udp, DnsOverHttpsMode=off, QuicAllowed=0 (restart ' + $p.Browser + ' to apply)')
    }
    $profiles = @(Get-FirefoxProfiles $AppData)
    if ($profiles.Count -eq 0) {
        $out += 'Firefox: no profile found (not installed, or not used by this user)'
    }
    foreach ($dir in $profiles) {
        try {
            Set-FirefoxRelayOnly $dir
            $out += ('Firefox profile ' + (Split-Path -Leaf $dir) + ': user.js relay_only=true, trr.mode=5 (restart Firefox to apply)')
        } catch {
            $out += ('WARN: Firefox profile ' + (Split-Path -Leaf $dir) + ': ' + $_.Exception.Message)
        }
    }
    return $out
}
