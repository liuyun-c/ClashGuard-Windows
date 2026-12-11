<#
.SYNOPSIS
  End-to-end test of the kill switch on a real Windows: install, cut the network, heal, turn off,
  restore; and taking over an install of the old version (ClashGuard 0.12.1).

.DESCRIPTION
  It changes this PC's network filters, scheduled tasks, Program Files and browser policies, and
  cuts the network on purpose. So it runs only on a throwaway GitHub-hosted runner (the e2e job in
  .github\workflows\build.yml runs it as administrator), never on a PC someone uses.

  The core runs a minimal config: its TUN, fake-ip DNS, everything DIRECT. What is tested is the
  kill switch around it, not routing through nodes (test.ps1 checks the profiles).

  The runner's own programs (Runner.Listener, Runner.Worker) are set as direct programs, so the
  job keeps its connection to GitHub while the network is cut for everything else, this script
  included.

    e2e.ps1 -Scenario fresh   -Release <release folder>
    e2e.ps1 -Scenario migrate -Release <release folder> -OldZip <ClashGuard-v0.12.1.zip>

  Exit 0: all passed.
#>
param(
    [Parameter(Mandatory = $true)][ValidateSet('fresh', 'migrate')][string]$Scenario,
    [Parameter(Mandatory = $true)][string]$Release,
    [string]$OldZip = ''
)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    Write-Host 'e2e.ps1 cuts this PC''s network and changes its system settings: it runs only on a GitHub-hosted runner.'
    exit 2
}
$Release = (Resolve-Path -LiteralPath $Release).Path
$scripts = Join-Path $Release 'scripts'
$guard = 'C:\Program Files\ExitLock'
$work = 'C:\e2e'
New-Item -ItemType Directory -Path $work -Force | Out-Null
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$ps51 = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$script:pass = 0
$script:fail = 0

function Check([bool]$Ok, [string]$Name, [string]$Detail = '') {
    if ($Ok) { $script:pass++; Write-Host ('PASS ' + $Name) }
    else { $script:fail++; Write-Host ('FAIL ' + $Name + $(if ($Detail) { ' : ' + $Detail } else { '' })) }
}
function Step([string]$Text) { Write-Host ''; Write-Host ('== ' + $Text) }

# A script in its own Windows PowerShell, as the tray runs them; its output indented. The exit code.
function Invoke-Script([string]$File, [string[]]$Arguments) {
    $ErrorActionPreference = 'Continue'
    Write-Host ('> ' + $File + ' ' + ($Arguments -join ' '))
    & $ps51 -NoProfile -ExecutionPolicy Bypass -File $File @Arguments 2>&1 | ForEach-Object { Write-Host ('    ' + $_) }
    return [int]$LASTEXITCODE
}

# The HTTP code of one request around any proxy setting ('000': it did not connect).
function Get-Code([string]$Url, [int]$Max = 10) {
    $ErrorActionPreference = 'Continue'
    $out = & (Join-Path $env:SystemRoot 'System32\curl.exe') --noproxy '*' -s -o NUL -w '%{http_code}' --max-time $Max $Url 2>$null
    return ([string]$out).Trim()
}

function Wait-Until([scriptblock]$Condition, [int]$Seconds) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $deadline) {
        if (& $Condition) { return $true }
        Start-Sleep -Milliseconds 500
    }
    return [bool](& $Condition)
}

function Get-Nic([string]$Name) {
    foreach ($n in [Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces()) {
        if ($n.Name -eq $Name) { return [string]$n.OperationalStatus }
    }
    return ''
}

function Get-TaskNames([string]$Pattern) {
    return @(Get-ScheduledTask -TaskPath '\' -ErrorAction SilentlyContinue | Where-Object { $_.TaskName -match $Pattern } | ForEach-Object { $_.TaskName } | Sort-Object)
}

function Test-Tcp([string]$Ip, [int]$Port) {
    $c = New-Object Net.Sockets.TcpClient
    try { $t = $c.ConnectAsync($Ip, $Port); return ($t.Wait(5000) -and $c.Connected) }
    catch { return $false }
    finally { $c.Close() }
}

function Test-Dns {
    try { [void](Resolve-DnsName -Name 'example.com' -Server '8.8.8.8' -DnsOnly -QuickTimeout -ErrorAction Stop); return $true }
    catch { return $false }
}

# The minimal core config: the core's TUN, fake-ip DNS through the TUN, everything DIRECT.
function Write-CoreConfig([string]$Tun, [string]$Header) {
    $yaml = @"
$Header
mixed-port: 7897
allow-lan: false
mode: rule
log-level: warning
ipv6: false
external-controller: 127.0.0.1:47897
secret: e2e0123456789abcdef0123456789abc
tun:
  enable: true
  stack: mixed
  device: $Tun
  auto-route: true
  auto-detect-interface: true
  strict-route: true
  dns-hijack:
    - any:53
dns:
  enable: true
  ipv6: false
  enhanced-mode: fake-ip
  fake-ip-range: 198.18.0.1/16
  nameserver:
    - 1.1.1.1
    - 8.8.8.8
rules:
  - MATCH,DIRECT
"@
    # LF line ends, as ExitLock writes it (CoreHost.ComposeBuiltin), whatever git checked out here.
    $yaml = $yaml -replace "`r`n", "`n"
    $cfg = Join-Path $work 'config.yaml'
    $prof = Join-Path $work 'profile.yaml'
    [IO.File]::WriteAllText($cfg, $yaml, (New-Object Text.UTF8Encoding($false)))
    [IO.File]::WriteAllText($prof, $yaml, (New-Object Text.UTF8Encoding($false)))
    return @($cfg, $prof)
}

# The runner's programs go out directly, so the job keeps its connection while the network is cut
# (provjobd: the hosted runner's own agent, where there is one).
function Write-DirectApps([string]$Dir) {
    $paths = @(Get-Process -Name 'Runner.Listener', 'Runner.Worker', 'provjobd' -ErrorAction SilentlyContinue |
        ForEach-Object { $_.Path } | Where-Object { $_ } | Sort-Object -Unique)
    New-Item -ItemType Directory -Path $Dir -Force | Out-Null
    [IO.File]::WriteAllLines((Join-Path $Dir 'direct-apps.txt'), [string[]]$paths)
    Write-Host ('direct programs (the runner): ' + ($paths -join ', '))
}

$desk = [Environment]::GetFolderPath('Desktop')
$restoreNetwork = -join [char[]](0x6062, 0x590D, 0x7F51, 0x7EDC)

try {
    Add-Type -Path (Join-Path $scripts 'wfp.cs')
    Check ((Get-Code 'https://www.google.com/generate_204') -eq '204') 'the runner is online before anything is installed'

    if ($Scenario -eq 'migrate') {
        Step 'the old version: ClashGuard 0.12.1 with its built-in core, protection on'
        if (-not $OldZip -or -not (Test-Path -LiteralPath $OldZip)) { throw ('-OldZip missing: ' + $OldZip) }
        $oldDir = Join-Path $work 'old'
        Expand-Archive -LiteralPath $OldZip -DestinationPath $oldDir -Force
        $oldExe = Get-ChildItem -LiteralPath $oldDir -Recurse -Filter 'ClashGuard.exe' | Select-Object -First 1
        if (-not $oldExe) { throw 'ClashGuard.exe not found in the old zip' }
        $oldScripts = Join-Path $oldExe.DirectoryName 'scripts'
        $files = Write-CoreConfig 'ClashGuard' '# Generated by ClashGuard 0.12.1 (e2e)'
        Write-DirectApps 'C:\Program Files\ClashGuard'
        $code = Invoke-Script (Join-Path $oldScripts 'core_install.ps1') @('-ConfigFile', $files[0], '-ProfileFile', $files[1], '-UserSid', $sid)
        Check ($code -eq 0) 'old core_install.ps1' ('exit ' + $code)
        $code = Invoke-Script (Join-Path $oldScripts 'deploy.ps1') @('-Core', 'builtin', '-SkipAcceptance', '-UserSid', $sid)
        Check ($code -eq 0) 'old deploy.ps1' ('exit ' + $code)
        $tasks = (Get-TaskNames '^ClashGuard') -join ','
        Check ($tasks -eq 'ClashGuard,ClashGuardCore,ClashGuardRepair') 'old tasks' $tasks
        Check ((Get-Nic 'ClashGuard') -eq 'Up') 'old TUN ClashGuard up'
        $s = [ExitLockWfp.Guard]::Read()
        Check $s.On 'old kill switch on (read with this version: same keys)' ([string]$s)
        Check ((Get-Code 'https://www.google.com/generate_204') -eq '204') 'online through the old core'
        Check (Test-Path -LiteralPath (Join-Path $desk ('ClashGuard ' + $restoreNetwork + '.lnk'))) 'old desktop shortcut'

        Step 'taken over by this version: deploy.ps1'
        $code = Invoke-Script (Join-Path $scripts 'deploy.ps1') @('-Core', 'keep', '-SkipAcceptance', '-UserSid', $sid)
        Check ($code -eq 0) 'deploy.ps1 takes over' ('exit ' + $code)
        $tasks = (Get-TaskNames '^ClashGuard') -join ','
        Check ($tasks -eq '') 'no ClashGuard task left' $tasks
        Check (-not (Test-Path -LiteralPath 'C:\Program Files\ClashGuard') -and -not (Test-Path -LiteralPath 'C:\ProgramData\ClashGuard')) 'old folders renamed'
        foreach ($f in 'off.ps1', 'restore.ps1', 'watchdog.ps1', 'wfp.cs', 'direct-apps.txt', 'backup-path.txt', 'core-host.txt', 'core\exitlock-mihomo.exe') {
            Check (Test-Path -LiteralPath (Join-Path $guard $f)) ('carried over: ' + $f)
        }
        $offText = [IO.File]::ReadAllText((Join-Path $guard 'off.ps1'))
        Check ($offText -match 'ExitLock' -and $offText -notmatch 'Program Files\\ClashGuard') 'off.ps1 is this version''s'
        $cfgText = [IO.File]::ReadAllText('C:\ProgramData\ExitLock\core\config.yaml')
        Check ($cfgText -match '(?m)^\s+device:\s*ExitLock\s*$') 'config: TUN renamed to ExitLock'
        $hostText = [IO.File]::ReadAllText((Join-Path $guard 'core-host.txt'))
        Check ($hostText -match 'exitlock-mihomo' -and $hostText -notmatch '(?i)clashguard') 'core-host.txt: new names' ($hostText -replace '\r?\n', ' ; ')
        Check (-not (Get-Process -Name 'clashguard-mihomo' -ErrorAction SilentlyContinue)) 'old core stopped'
        Check (-not (Test-Path -LiteralPath (Join-Path $desk ('ClashGuard ' + $restoreNetwork + '.lnk')))) 'old desktop shortcut removed'
    } else {
        Step 'fresh install: the built-in core, then protection on'
        $files = Write-CoreConfig 'ExitLock' '# Generated by ExitLock (e2e)'
        $code = Invoke-Script (Join-Path $scripts 'core_install.ps1') @('-ConfigFile', $files[0], '-ProfileFile', $files[1], '-UserSid', $sid)
        Check ($code -eq 0) 'core_install.ps1' ('exit ' + $code)
        Write-DirectApps $guard
        $code = Invoke-Script (Join-Path $scripts 'deploy.ps1') @('-Core', 'builtin', '-SkipAcceptance', '-UserSid', $sid)
        Check ($code -eq 0) 'deploy.ps1' ('exit ' + $code)
    }

    Step 'protected'
    $tasks = (Get-TaskNames '^ExitLock') -join ','
    Check ($tasks -eq 'ExitLock,ExitLockCore,ExitLockRepair') 'tasks' $tasks
    Check ((Get-Nic 'ExitLock') -eq 'Up') 'TUN ExitLock up'
    Check ([bool](Get-Process -Name 'exitlock-mihomo' -ErrorAction SilentlyContinue)) 'core exitlock-mihomo runs'
    $s = [ExitLockWfp.Guard]::Read()
    Check ($s.On -and $s.DirectFilters -gt 0) 'kill switch on, with the direct programs' ([string]$s)
    . (Join-Path $scripts 'corehost.ps1')
    $h = Read-CoreHost
    $direct = @(Get-Content -LiteralPath (Join-Path $guard 'direct-apps.txt') | Where-Object { $_.Trim() })
    $diff = [ExitLockWfp.Guard]::Verify([ExitLockWfp.Guard]::MakePlan([string[]]@($h.allow), $h.tun, [string[]]$direct))
    Check (-not $diff) 'filters as planned for the core and direct programs' $diff
    Check (Test-Path -LiteralPath (Join-Path $desk ('ExitLock ' + $restoreNetwork + '.lnk'))) 'desktop shortcut ExitLock'
    Check ((Get-Code 'https://www.google.com/generate_204') -eq '204') 'online through the TUN'
    $probe = [ExitLockWfp.Guard]::ProbeBypass(5000)
    Check ($probe.StartsWith('blocked')) 'a connection around the TUN is blocked' $probe

    Step 'the core stops: the network is cut, not leaked'
    # Disabled and stopped: a watchdog run already going would start the core again.
    foreach ($t in 'ExitLock', 'ExitLockRepair', 'ExitLockCore') {
        Disable-ScheduledTask -TaskName $t | Out-Null
        Stop-ScheduledTask -TaskName $t -ErrorAction SilentlyContinue
    }
    Get-Process -Name 'exitlock-mihomo' -ErrorAction SilentlyContinue | Stop-Process -Force
    Check (Wait-Until { (Get-Nic 'ExitLock') -ne 'Up' } 20) 'TUN gone'
    Check ((Get-Code 'https://www.google.com/generate_204') -eq '000') 'no HTTPS without the core'
    Check ((Get-Code 'http://1.1.1.1/cdn-cgi/trace') -eq '000') 'no plain IP without the core'
    Check (-not (Test-Tcp '8.8.8.8' 443)) 'no TCP without the core'
    Check (-not (Test-Dns)) 'no DNS without the core'
    Check ([ExitLockWfp.Guard]::Read().On) 'filters still on'

    Step 'the core is back: online again'
    foreach ($t in 'ExitLock', 'ExitLockRepair', 'ExitLockCore') { Enable-ScheduledTask -TaskName $t | Out-Null }
    Start-ScheduledTask -TaskName 'ExitLockCore'
    Check (Wait-Until { (Get-Nic 'ExitLock') -eq 'Up' } 40) 'TUN up again'
    Check (Wait-Until { (Get-Code 'https://www.google.com/generate_204') -eq '204' } 40) 'online again'

    Step 'a core that died is started again (its task, the watchdog)'
    Get-Process -Name 'exitlock-mihomo' -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Seconds 3
    Check ((Get-Code 'https://www.google.com/generate_204' 5) -eq '000') 'offline while the core is down'
    Check (Wait-Until { (Get-Nic 'ExitLock') -eq 'Up' } 180) 'core back within 3 minutes'
    Check (Wait-Until { (Get-Code 'https://www.google.com/generate_204') -eq '204' } 40) 'online after the core came back'

    Step 'off.ps1: protection off'
    $code = Invoke-Script (Join-Path $guard 'off.ps1') @()
    Check ($code -eq 0) 'off.ps1' ('exit ' + $code)
    $s = [ExitLockWfp.Guard]::Read()
    Check (-not $s.SubLayer -and $s.Filters -eq 0) 'filters removed' ([string]$s)
    $probe = [ExitLockWfp.Guard]::ProbeBypass(5000)
    Check (-not $probe.StartsWith('blocked')) 'a connection around the TUN gets out now' $probe

    Step 'restore.ps1: back to the pre-install state'
    $code = Invoke-Script (Join-Path $guard 'restore.ps1') @()
    Check ($code -eq 0) 'restore.ps1' ('exit ' + $code)
    $tasks = (Get-TaskNames '^(ExitLock|ClashGuard)') -join ','
    Check ($tasks -eq '') 'no task left' $tasks
    Check (-not (Get-Process -Name 'exitlock-mihomo' -ErrorAction SilentlyContinue)) 'core stopped'
    Check (-not (Test-Path -LiteralPath (Join-Path $guard 'core'))) 'core removed'
    Check (Wait-Until { (Get-Code 'https://www.google.com/generate_204') -eq '204' } 30) 'online directly'
} catch {
    $script:fail++
    Write-Host ('FAIL stopped: ' + $_ + ' at ' + $_.InvocationInfo.PositionMessage)
}

Write-Host ''
Write-Host ('e2e ' + $Scenario + ': ' + $script:pass + ' passed, ' + $script:fail + ' failed')
exit $(if ($script:fail -eq 0) { 0 } else { 1 })
