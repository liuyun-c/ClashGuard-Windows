#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Takes over an install from when this program was called ClashGuard (0.12 and earlier).

.DESCRIPTION
  Its scheduled tasks are stopped and removed, its folders renamed (C:\Program Files\ClashGuard
  and C:\ProgramData\ClashGuard become ...\ExitLock), its built-in core's files and settings carried
  over under the new names, and the kill switch filters pointed at the new paths. Nothing is
  entered again: nodes, direct programs, the first backup (to restore the pre-install state) stay.

  The filters stay in place throughout: their keys are the same as before (see wfp.cs), so the
  PC is offline for a moment while the old core is stopped, never online around the proxy.
  The caller (deploy.ps1, core_install.ps1) then starts the core and registers the new tasks.

  Run before anything else in those scripts; returns at once when there is nothing to take over.
  Exit 0: done, or nothing to do. Exit 1: failed (the log says where); running deploy again
  goes on from there.
#>
param(
    [string]$LogFile = ''
)
$ErrorActionPreference = 'Stop'

$oldGuard = 'C:\Program Files\ClashGuard'
$oldHome = 'C:\ProgramData\ClashGuard'
$newGuard = 'C:\Program Files\ExitLock'
$newHome = 'C:\ProgramData\ExitLock'
$oldCoreName = 'clashguard-mihomo'

# The old tasks (ClashGuard, ClashGuardRepair, ClashGuardCore). Through COM: a few ms.
function Get-LegacyTaskNames {
    try {
        $s = New-Object -ComObject Schedule.Service
        $s.Connect()
        return @($s.GetFolder('\').GetTasks(1) | ForEach-Object { [string]$_.Name } | Where-Object { $_ -match '^ClashGuard' })
    } catch {
        return @(Get-ScheduledTask -TaskPath '\' -ErrorAction SilentlyContinue | Where-Object { $_.TaskName -match '^ClashGuard' } | ForEach-Object { $_.TaskName })
    }
}

$tasks = @(Get-LegacyTaskNames)
if (-not (Test-Path -LiteralPath $oldGuard) -and -not (Test-Path -LiteralPath $oldHome) -and $tasks.Count -eq 0) { exit 0 }

function Log($m) {
    $line = '[' + (Get-Date -Format 'HH:mm:ss') + '] migrate: ' + $m
    if ($LogFile) { try { $line | Out-File $LogFile -Append -Encoding utf8 } catch { } }
    Write-Host $line
}

try {
    Log 'an install from when this program was called ClashGuard: taking it over'

    # 1. Its tasks, the watchdog's first: it would put back filters that let only the old core out.
    #    Stopping a task ends the run in progress too.
    foreach ($n in @($tasks | Sort-Object { $_ -eq 'ClashGuardCore' })) {
        try { Disable-ScheduledTask -TaskName $n -ErrorAction Stop | Out-Null } catch { }
        try { Stop-ScheduledTask -TaskName $n -ErrorAction Stop } catch { }
        Unregister-ScheduledTask -TaskName $n -Confirm:$false -ErrorAction SilentlyContinue
        Log ('task ' + $n + ' removed')
    }
    # The old core: a second TUN next to the new core's would take this PC's traffic.
    $p = @(Get-Process -Name $oldCoreName -ErrorAction SilentlyContinue)
    if ($p.Count -gt 0) {
        $p | Stop-Process -Force -ErrorAction SilentlyContinue
        for ($i = 0; $i -lt 40 -and (Get-Process -Name $oldCoreName -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 250 }
        Log 'old core stopped'
    }

    # 2. The program folder (the helper scripts, the first backup's location, the direct programs,
    #    which core is guarded, the built-in core). Renamed when there is no new one yet.
    if (Test-Path -LiteralPath $oldGuard) {
        $moved = $false
        if (-not (Test-Path -LiteralPath $newGuard)) {
            # A log a stopped task had open can take a moment to close.
            for ($i = 0; $i -lt 10 -and -not $moved; $i++) {
                try { Move-Item -LiteralPath $oldGuard -Destination $newGuard -ErrorAction Stop; $moved = $true }
                catch { Start-Sleep -Milliseconds 500 }
            }
            if ($moved) { Log ($oldGuard + ' -> ' + $newGuard) }
        }
        if (-not $moved) {
            # Both are there (or the rename was refused): what the new one lacks is copied over.
            New-Item -ItemType Directory -Path $newGuard -Force | Out-Null
            foreach ($f in Get-ChildItem -LiteralPath $oldGuard -Recurse -File -ErrorAction SilentlyContinue) {
                $rel = $f.FullName.Substring($oldGuard.Length).TrimStart('\')
                $to = Join-Path $newGuard $rel
                if (Test-Path -LiteralPath $to) { continue }
                New-Item -ItemType Directory -Path (Split-Path -Parent $to) -Force | Out-Null
                Copy-Item -LiteralPath $f.FullName -Destination $to
            }
            Log ('copied from ' + $oldGuard + ' what ' + $newGuard + ' lacked')
            try { Remove-Item -LiteralPath $oldGuard -Recurse -Force -ErrorAction Stop; Log ($oldGuard + ' removed') }
            catch { Log ('WARN: ' + $oldGuard + ' not removed (' + $_.Exception.Message + '); nothing runs from it any more') }
        }
    }
    # The built-in core's program under its new name (the core-host.txt below names it).
    $coreDir = Join-Path $newGuard 'core'
    $oldExe = Join-Path $coreDir ($oldCoreName + '.exe')
    $newExe = Join-Path $coreDir 'exitlock-mihomo.exe'
    if (Test-Path -LiteralPath $oldExe) {
        if (-not (Test-Path -LiteralPath $newExe)) { Move-Item -LiteralPath $oldExe -Destination $newExe; Log 'core program renamed to exitlock-mihomo.exe' }
        else { Remove-Item -LiteralPath $oldExe -Force -ErrorAction SilentlyContinue }
    }
    Get-ChildItem -LiteralPath $coreDir -Filter ($oldCoreName + '*') -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
    # This version's helper scripts: the old ones name the old folder (the off script above all).
    if (Test-Path -LiteralPath $newGuard) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'wfp.cs') -Destination (Join-Path $newGuard 'wfp.cs') -Force
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'killswitch_watchdog.ps1') -Destination (Join-Path $newGuard 'watchdog.ps1') -Force
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'killswitch_off.ps1') -Destination (Join-Path $newGuard 'off.ps1') -Force
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'acceptance.ps1') -Destination (Join-Path $newGuard 'acceptance.ps1') -Force
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'corehost.ps1') -Destination (Join-Path $newGuard 'corehost.ps1') -Force
        if (Test-Path -LiteralPath (Join-Path $newGuard 'restore.ps1')) {
            Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'restore.ps1') -Destination (Join-Path $newGuard 'restore.ps1') -Force
        }
        Log 'helper scripts replaced with this version'
    }

    # 3. The built-in core's home (the profile with the nodes, its config, the geo databases).
    if (Test-Path -LiteralPath $oldHome) {
        if (-not (Test-Path -LiteralPath $newHome)) {
            Move-Item -LiteralPath $oldHome -Destination $newHome
            Log ($oldHome + ' -> ' + $newHome)
        } else {
            Log ('WARN: ' + $newHome + ' is there already and is kept; ' + $oldHome + ' left as it is')
        }
    }
    # Its config names its TUN adapter: the new name, so the checks find it. (?m)$ is only before
    # LF, so a line may end in CR LF too.
    $cfg = Join-Path $newHome 'core\config.yaml'
    if (Test-Path -LiteralPath $cfg) {
        $t = [IO.File]::ReadAllText($cfg)
        $n = [regex]::Replace($t, '(?m)^([ \t]+device:[ \t]*)["'']?ClashGuard["'']?([ \t]*\r?)$', '${1}ExitLock${2}')
        $n = [regex]::Replace($n, '(?m)^# ClashGuard built-in core:', '# ExitLock built-in core:')
        if ($n -ne $t) { [IO.File]::WriteAllText($cfg, $n, (New-Object Text.UTF8Encoding($false))); Log 'built-in core config: TUN adapter ExitLock' }
    }

    # 4. Which core is guarded: the built-in one under its new names.
    . (Join-Path $PSScriptRoot 'corehost.ps1')
    $h = Read-CoreHost
    if ($h -and $h.kind -eq 'builtin') {
        $port = if ($h.port) { $h.port } else { 7897 }
        $h = New-BuiltinHost $port
        Write-CoreHost $h
        Log ('core-host.txt: built-in core, port ' + $port)
    }

    # 5. The filters (when protection is on) let the core out from its new path. Same keys, one
    #    transaction: they are replaced, never taken off.
    if ($h) {
        if (-not ('ExitLockWfp.Guard' -as [type])) { Add-Type -Path (Join-Path $PSScriptRoot 'wfp.cs') }
        $s = [ExitLockWfp.Guard]::Read()
        if ($s.SubLayer -or $s.Filters -gt 0) {
            $direct = @()
            $directFile = Join-Path $newGuard 'direct-apps.txt'
            if (Test-Path -LiteralPath $directFile) {
                $direct = @(Get-Content -LiteralPath $directFile -Encoding UTF8 | ForEach-Object { $_.Trim() } | Where-Object { $_ })
            }
            $plan = [ExitLockWfp.Guard]::MakePlan([string[]]@($h.allow), $h.tun, [string[]]$direct)
            if ($plan.CorePaths.Count -gt 0) {
                [ExitLockWfp.Guard]::Apply($plan)
                Log ('filters now permit ' + ($plan.CorePaths -join ', '))
            } else {
                Log 'WARN: the core program is not there; the filters are left as they are'
            }
        }
    }

    # 6. The desktop shortcut that turns protection off ran the old folder's script: one under the
    #    new name runs the new one (made as deploy.ps1 makes it; the name is built from char codes,
    #    this file is not UTF-8 BOM), then the old one goes.
    $desk = [Environment]::GetFolderPath('Desktop')
    $restoreNetwork = -join [char[]](0x6062, 0x590D, 0x7F51, 0x7EDC)
    $oldLnk = Join-Path $desk ('ClashGuard ' + $restoreNetwork + '.lnk')
    $off = Join-Path $newGuard 'off.ps1'
    if ((Test-Path -LiteralPath $oldLnk) -and (Test-Path -LiteralPath $off)) {
        try {
            $lnk = Join-Path $desk ('ExitLock ' + $restoreNetwork + '.lnk')
            $tmp = Join-Path $newGuard 'restore-network.tmp.lnk'
            $sc = (New-Object -ComObject WScript.Shell).CreateShortcut($tmp)
            $sc.TargetPath = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
            $sc.Arguments = '-NoProfile -ExecutionPolicy Bypass -NoExit -File "' + $off + '"'
            $sc.WorkingDirectory = $newGuard
            $sc.Description = 'ExitLock: turn the kill switch off and restore the network'
            $sc.Save()
            $bytes = [IO.File]::ReadAllBytes($tmp)
            $bytes[0x15] = $bytes[0x15] -bor 0x20   # SLDF_RUNAS_USER (Run as administrator)
            [IO.File]::WriteAllBytes($lnk, $bytes)
            Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue
            Remove-Item -LiteralPath $oldLnk -Force -ErrorAction SilentlyContinue
            Log ('desktop shortcut: ' + $lnk)
        } catch {
            Log ('WARN: desktop shortcut not renamed: ' + $_.Exception.Message)
        }
    }

    Log 'taken over'
    exit 0
} catch {
    Log ('FAIL: ' + $_)
    exit 1
}
