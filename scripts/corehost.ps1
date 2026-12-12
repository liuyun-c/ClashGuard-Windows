<#
  The Clash core ExitLock guards when it is not Clash Verge's: ExitLock's own core
  (kind=builtin, scripts\core_install.ps1) or the core of another client such as Mihomo Party,
  FlClash or Clash Nyanpasu (kind=client). The choice is core-host.txt in the admin-only guard
  dir; no file means Clash Verge, which every script handles as before.

  core-host.txt holds one key=value per line; allow, coreproc and guiproc may repeat:
    kind      builtin | client
    name      shown to the user (Mihomo Party, FlClash ...)
    allow     a program the kill switch lets out directly (the core, its service, its window)
    coreproc  the core's process name, without .exe
    guiproc   the client's window process name (none for builtin)
    gui       the client's program, to start it again
    service   a Windows service that runs the core and is kept running
    task      the scheduled task that runs the core (builtin: ExitLockCore)
    tun       the TUN adapter's name
    config    the core's config file (controller, secret, ports)
    controller pipe:<name> or http:<host:port>, when the config does not say
    port      the proxy port (mixed-port)
    setup     a regex of installer process names: the service is left alone while one runs

  Dot-sourced from the repo and from the guard dir, so it only defines functions.
#>

$CoreHostFile = 'C:\Program Files\ExitLock\core-host.txt'
$BuiltinCoreDir = 'C:\Program Files\ExitLock\core'
$BuiltinHome = 'C:\ProgramData\ExitLock\core'
$BuiltinCoreExe = 'exitlock-mihomo.exe'
$BuiltinTask = 'ExitLockCore'
$BuiltinTun = 'ExitLock'

function New-CoreHost {
    return @{ kind = ''; name = ''; gui = ''; service = ''; task = ''; tun = ''; config = ''; controller = ''; setup = ''; port = 0
              allow = @(); coreproc = @(); guiproc = @() }
}

# The core-host.txt in the guard dir, or $null (Clash Verge).
function Read-CoreHost([string]$Path = $CoreHostFile) {
    if (-not (Test-Path -LiteralPath $Path)) { return $null }
    try { $lines = [IO.File]::ReadAllLines($Path) } catch { return $null }
    return (ConvertFrom-CoreHost $lines)
}

function ConvertFrom-CoreHost([string[]]$Lines) {
    $h = New-CoreHost
    foreach ($line in $Lines) {
        $t = ([string]$line).Trim()
        if (-not $t -or $t.StartsWith('#')) { continue }
        $i = $t.IndexOf('=')
        if ($i -lt 1) { continue }
        $k = $t.Substring(0, $i).Trim().ToLowerInvariant()
        $v = $t.Substring($i + 1).Trim()
        if (-not $v) { continue }
        if ($k -eq 'allow' -or $k -eq 'coreproc' -or $k -eq 'guiproc') { $h[$k] = @($h[$k]) + $v }
        elseif ($k -eq 'port') { $n = 0; if ([int]::TryParse($v, [ref]$n) -and $n -gt 0 -and $n -lt 65536) { $h.port = $n } }
        elseif ($h.ContainsKey($k)) { $h[$k] = $v }
    }
    if ($h.kind -ne 'builtin' -and $h.kind -ne 'client') { return $null }
    if (-not $h.name) { $h.name = if ($h.kind -eq 'builtin') { 'ExitLock' } else { 'Clash' } }
    return $h
}

function ConvertTo-CoreHost($H) {
    $out = New-Object System.Collections.Generic.List[string]
    foreach ($k in 'kind', 'name', 'gui', 'service', 'task', 'tun', 'config', 'controller', 'setup') {
        if ($H[$k]) { $out.Add($k + '=' + $H[$k]) }
    }
    if ($H.port) { $out.Add('port=' + $H.port) }
    foreach ($k in 'allow', 'coreproc', 'guiproc') {
        foreach ($v in @($H[$k])) { if ($v) { $out.Add($k + '=' + $v) } }
    }
    return [string[]]$out
}

function Write-CoreHost($H, [string]$Path = $CoreHostFile) {
    New-Item -ItemType Directory -Path (Split-Path -Parent $Path) -Force | Out-Null
    [IO.File]::WriteAllLines($Path, (ConvertTo-CoreHost $H), (New-Object System.Text.UTF8Encoding($false)))
}

# ExitLock's own core (scripts\core_install.ps1 puts it in place).
function New-BuiltinHost([int]$Port = 7897) {
    $h = New-CoreHost
    $h.kind = 'builtin'
    $h.name = 'ExitLock'
    $h.task = $BuiltinTask
    $h.tun = $BuiltinTun
    $h.config = Join-Path $BuiltinHome 'config.yaml'
    $h.port = $Port
    $h.allow = @(Join-Path $BuiltinCoreDir $BuiltinCoreExe)
    $h.coreproc = @([IO.Path]::GetFileNameWithoutExtension($BuiltinCoreExe))
    return $h
}

# The built-in core's TUN adapter is up.
function Test-BuiltinTun {
    return [bool](Get-NetAdapter -Name $BuiltinTun -ErrorAction SilentlyContinue | Where-Object { [string]$_.Status -eq 'Up' })
}

# The core's log lines worth keeping when it starts without its TUN: errors, and warnings about
# the TUN, without the time; connection lines are left out (they name the sites visited), web
# addresses (a subscription's carries its token) and public IPv4 addresses (a node's) masked.
function Select-CoreSays([string[]]$Lines, [int]$Max = 6) {
    $out = New-Object System.Collections.Generic.List[string]
    foreach ($l in $Lines) {
        $t = [string]$l
        if ($t -notmatch 'level=(error|fatal)|^panic|(?i)level=warn\w*.*(tun|interface|adapter|wintun|route)') { continue }
        if ($t -match 'msg="?\[(TCP|UDP)\]') { continue }
        $t = $t -replace '^time="[^"]*"\s*', ''
        $t = $t -replace '(?i)\b[a-z][a-z0-9+.-]*://\S+', '<url>'
        $t = [regex]::Replace($t, '\b(\d{1,3})\.(\d{1,3})\.\d{1,3}\.\d{1,3}\b', {
            param($m)
            $a = [int]$m.Groups[1].Value; $b = [int]$m.Groups[2].Value
            $keep = $a -eq 10 -or $a -eq 127 -or $a -eq 0 -or ($a -eq 192 -and $b -eq 168) -or ($a -eq 172 -and $b -ge 16 -and $b -le 31) -or
                    ($a -eq 198 -and ($b -eq 18 -or $b -eq 19)) -or ($a -eq 169 -and $b -eq 254) -or $a -ge 224
            if ($keep) { $m.Value } else { 'x.x.x.x' }
        })
        $out.Add($t.Trim())
    }
    return [string[]]@($out | Select-Object -Last $Max)
}

# What the built-in core says as it starts: its task stopped, the core run here for up to
# $Seconds with its output kept, then stopped again (the caller starts the task). @{ Up = its TUN
# came up meanwhile; Exited = it quit by itself; Lines = Select-CoreSays of its output }.
function Get-BuiltinCoreSays([int]$Seconds = 8) {
    $exe = Join-Path $BuiltinCoreDir $BuiltinCoreExe
    $cfg = Join-Path $BuiltinHome 'config.yaml'
    $name = [IO.Path]::GetFileNameWithoutExtension($BuiltinCoreExe)
    $r = @{ Up = $false; Exited = $false; Lines = @() }
    try { Stop-ScheduledTask -TaskName $BuiltinTask -ErrorAction SilentlyContinue } catch { }
    Get-Process -Name $name -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    for ($i = 0; $i -lt 20 -and (Get-Process -Name $name -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 250 }
    $base = Join-Path $env:TEMP ('exitlock-core-' + [guid]::NewGuid().ToString('N'))
    try {
        $p = Start-Process -FilePath $exe -ArgumentList @('-d', ('"' + $BuiltinHome + '"'), '-f', ('"' + $cfg + '"')) -NoNewWindow -PassThru `
            -RedirectStandardOutput ($base + '.out') -RedirectStandardError ($base + '.err')
        $deadline = (Get-Date).AddSeconds($Seconds)
        while ((Get-Date) -lt $deadline -and -not $p.HasExited) {
            if (Test-BuiltinTun) { $r.Up = $true; Start-Sleep -Seconds 1; break }
            Start-Sleep -Milliseconds 500
        }
        $r.Exited = $p.HasExited
        if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue; $p.WaitForExit(5000) | Out-Null }
        $lines = @()
        foreach ($f in ($base + '.out'), ($base + '.err')) { if (Test-Path -LiteralPath $f) { $lines += @(Get-Content -LiteralPath $f -Encoding UTF8 -ErrorAction SilentlyContinue) } }
        $r.Lines = Select-CoreSays ([string[]]$lines)
    } catch {
        $r.Lines = @('could not run the core here: ' + $_.Exception.Message)
    } finally {
        Remove-Item -LiteralPath ($base + '.out'), ($base + '.err') -Force -ErrorAction SilentlyContinue
    }
    return $r
}

# Clash Verge's service starts the core it ran last as soon as the service starts, window or not.
# At boot that core takes the TUN address (198.18.0.1) and port 7897, and the core chosen instead
# (ExitLock's own or another client's) is left without its TUN. While another core is chosen,
# the service starts on demand only; its start type before is kept for -Remove.
$VergeService = 'clash_verge_service'
$VergeServiceStartFile = 'C:\Program Files\ExitLock\verge-service-start.txt'
$VergeCoreNames = @('verge-mihomo', 'verge-mihomo-alpha')

# A core process that runs, by its command line: not a config test (-t), which ends by itself in a
# moment and holds nothing. No command line to read: counted as running.
function Test-RunningCoreCommand([string]$CommandLine) {
    return ($CommandLine -notmatch '(^|\s)-t(\s|$)')
}

# Clash Verge's cores that run (config tests left alone).
function Get-VergeCores {
    $filter = (@($VergeCoreNames | ForEach-Object { "Name='" + $_ + ".exe'" }) -join ' OR ')
    $ids = @(Get-CimInstance Win32_Process -Filter $filter -ErrorAction SilentlyContinue |
        Where-Object { Test-RunningCoreCommand ([string]$_.CommandLine) } | ForEach-Object { [int]$_.ProcessId })
    if ($ids.Count -eq 0) { return @() }
    return @(Get-Process -Id $ids -ErrorAction SilentlyContinue)
}

# Clash Verge's core running (it holds the TUN address and the port another core needs).
function Test-VergeCore {
    return (@(Get-VergeCores).Count -gt 0)
}

# Clash Verge's service kept from starting at boot, then it and its core stopped. Returns what
# was done, one line each.
function Stop-VergeService {
    $said = @()
    $key = 'HKLM:\SYSTEM\CurrentControlSet\Services\' + $VergeService
    $p = Get-ItemProperty -LiteralPath $key -ErrorAction SilentlyContinue
    if ($p -and [int]$p.Start -eq 2) {
        if (-not (Test-Path -LiteralPath $VergeServiceStartFile)) {
            $was = if ([int]$p.DelayedAutostart -eq 1) { 'delayed-auto' } else { 'auto' }
            [IO.File]::WriteAllText($VergeServiceStartFile, $was)
        }
        & sc.exe config $VergeService start= demand | Out-Null
        if ($LASTEXITCODE -eq 0) { $said += 'Clash Verge service set to start on demand (was automatic; kept in verge-service-start.txt)' }
        else { $said += ('WARN: Clash Verge service still starts automatically (sc.exe exit ' + $LASTEXITCODE + ')') }
    }
    # The service first: it starts a core ended under it again at once.
    $svc = Get-Service -Name $VergeService -ErrorAction SilentlyContinue
    if ($svc -and [string]$svc.Status -ne 'Stopped') {
        try { Stop-Service -Name $VergeService -Force -ErrorAction Stop; $said += 'Clash Verge service stopped' }
        catch { $said += ('WARN: Clash Verge service not stopped: ' + $_.Exception.Message) }
    }
    $cores = @(Get-VergeCores)
    if ($cores.Count -gt 0) {
        $cores | Stop-Process -Force -ErrorAction SilentlyContinue
        for ($i = 0; $i -lt 20 -and (Test-VergeCore); $i++) { Start-Sleep -Milliseconds 250 }
        $said += 'Clash Verge core ended'
    }
    return [string[]]$said
}

# Clash Verge's service starting at boot again, as it did before (Stop-VergeService). Returns
# what was done, or nothing.
function Restore-VergeServiceStart {
    if (-not (Test-Path -LiteralPath $VergeServiceStartFile)) { return }
    $mode = ''
    try { $mode = ([IO.File]::ReadAllText($VergeServiceStartFile)).Trim() } catch { }
    if ($mode -ne 'delayed-auto') { $mode = 'auto' }
    if (Get-Service -Name $VergeService -ErrorAction SilentlyContinue) {
        & sc.exe config $VergeService start= $mode | Out-Null
        if ($LASTEXITCODE -ne 0) { return ('WARN: Clash Verge service start type not restored (sc.exe exit ' + $LASTEXITCODE + ')') }
    }
    Remove-Item -LiteralPath $VergeServiceStartFile -Force -ErrorAction SilentlyContinue
    return ('Clash Verge service starts at boot again (' + $mode + ')')
}

# Clash Verge's start at login back as it was before this core was chosen: core_install.ps1's
# Stop-Verge kept its Run entry in verge-autostart.txt and set enable_auto_launch to false in its
# verge.yaml. Only when that file is there (it started at login then). Each step on its own;
# returns the lines for the caller's log. $UserSid: the signed-in user's (their Run key), else
# this account's.
$VergeAutostartFile = 'C:\Program Files\ExitLock\verge-autostart.txt'
function Restore-VergeAutostart([string]$UserSid, [string]$UserAppData) {
    if (-not (Test-Path -LiteralPath $VergeAutostartFile)) { return }
    $out = @()
    $runKey = if ($UserSid) { 'Registry::HKEY_USERS\' + $UserSid + '\Software\Microsoft\Windows\CurrentVersion\Run' } else { 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' }
    try {
        $cmd = ([IO.File]::ReadAllText($VergeAutostartFile, [Text.Encoding]::UTF8)).Trim()
        if ($cmd -and -not (Get-ItemProperty -LiteralPath $runKey -Name 'Clash Verge' -ErrorAction SilentlyContinue)) {
            # An account that never signed in here has no Run key yet.
            if (-not (Test-Path -LiteralPath $runKey)) { New-Item -Path $runKey -Force -ErrorAction Stop | Out-Null }
            New-ItemProperty -LiteralPath $runKey -Name 'Clash Verge' -Value $cmd -PropertyType String -Force -ErrorAction Stop | Out-Null
            $out += 'Clash Verge start at login restored'
        }
        Remove-Item -LiteralPath $VergeAutostartFile -Force -ErrorAction SilentlyContinue
    } catch { $out += ('WARN: Clash Verge start at login not restored (kept in verge-autostart.txt): ' + $_.Exception.Message) }
    try {
        $vy = if ($UserAppData) { Join-Path $UserAppData 'io.github.clash-verge-rev.clash-verge-rev\verge.yaml' } else { '' }
        if ($vy -and (Test-Path -LiteralPath $vy)) {
            $t = [IO.File]::ReadAllText($vy, [Text.Encoding]::UTF8)
            $n = [regex]::Replace($t, '(?m)^enable_auto_launch:[ \t]*\S+', 'enable_auto_launch: true')
            if ($n -ne $t) { [IO.File]::WriteAllText($vy, $n, (New-Object Text.UTF8Encoding($false))); $out += 'Clash Verge: enable_auto_launch true' }
        }
    } catch { $out += ('WARN: Clash Verge enable_auto_launch not restored: ' + $_.Exception.Message) }
    return [string[]]$out
}

# The signed-in user (the owner of the oldest Explorer), for a script run elevated with another
# account's credentials: their SID and Roaming folder, or $null at the sign-in screen.
function Get-SignedInUser {
    try {
        $ex = Get-CimInstance Win32_Process -Filter "Name='explorer.exe'" -ErrorAction Stop | Sort-Object CreationDate | Select-Object -First 1
        if (-not $ex) { return $null }
        $sid = [string](Invoke-CimMethod -InputObject $ex -MethodName GetOwnerSid -ErrorAction Stop).Sid
        if (-not $sid) { return $null }
        $prof = Get-CimInstance Win32_UserProfile -Filter ("SID='" + $sid + "'") -ErrorAction SilentlyContinue
        $roaming = if ($prof -and $prof.LocalPath) { Join-Path $prof.LocalPath 'AppData\Roaming' } else { '' }
        return [pscustomobject]@{ Sid = $sid; AppData = $roaming }
    } catch { return $null }
}

# A top-level scalar of a YAML config ('' when absent): mixed-port, secret, external-controller ...
function Get-YamlTop([string]$Text, [string]$Key) {
    $m = [regex]::Match([string]$Text, '(?m)^' + [regex]::Escape($Key) + ':[ \t]*["'']?([^"''\r\n#]*?)["'']?[ \t]*(?:#.*)?\r?$')
    if ($m.Success) { return $m.Groups[1].Value.Trim() }
    return ''
}

# tun.device of a YAML config ('' when none).
function Get-YamlTunDevice([string]$Text) {
    $m = [regex]::Match([string]$Text, '(?m)^tun:[ \t]*\r?\n(?:[ \t]+.*\r?\n|[ \t]*\r?\n)*?[ \t]+device:[ \t]*["'']?([^"''\r\n#]*?)["'']?[ \t]*(?:#.*)?\r?$')
    if ($m.Success) { return $m.Groups[1].Value.Trim() }
    return ''
}

function Get-HostConfigText($H) {
    if (-not $H -or -not $H.config -or -not (Test-Path -LiteralPath $H.config)) { return '' }
    try { return [IO.File]::ReadAllText($H.config) } catch { return '' }
}

# Where the core's API listens: @{ Endpoint = 'pipe:<name>' | 'http:<host:port>' | ''; Secret = '...' }.
function Get-HostController($H) {
    $t = Get-HostConfigText $H
    $secret = Get-YamlTop $t 'secret'
    $ep = [string]$H.controller
    if (-not $ep) {
        $pipe = Get-YamlTop $t 'external-controller-pipe'
        $http = Get-YamlTop $t 'external-controller'
        if ($pipe) { $ep = 'pipe:' + ($pipe -replace '^\\\\\.\\pipe\\', '') }
        elseif ($http) { $ep = 'http:' + ($http -replace '^0\.0\.0\.0:', '127.0.0.1:' -replace '^:', '127.0.0.1:') }
    }
    return @{ Endpoint = $ep; Secret = $secret }
}

# A stream to the core's API (named pipe or TCP), or $null.
function Open-ClashStream([string]$Endpoint, [int]$TimeoutMs = 3000) {
    try {
        if ($Endpoint -like 'pipe:*') {
            $c = New-Object System.IO.Pipes.NamedPipeClientStream('.', $Endpoint.Substring(5), [System.IO.Pipes.PipeDirection]::InOut)
            $c.Connect($TimeoutMs)
            return $c
        }
        if ($Endpoint -like 'http:*') {
            $hp = $Endpoint.Substring(5)
            $i = $hp.LastIndexOf(':')
            $tcp = New-Object System.Net.Sockets.TcpClient
            $ar = $tcp.BeginConnect($hp.Substring(0, $i), [int]$hp.Substring($i + 1), $null, $null)
            if (-not $ar.AsyncWaitHandle.WaitOne($TimeoutMs)) { $tcp.Close(); return $null }
            $tcp.EndConnect($ar)
            return $tcp.GetStream()
        }
    } catch { }
    return $null
}

function Split-CommandLine([string]$Line) {
    $out = New-Object System.Collections.Generic.List[string]
    foreach ($m in [regex]::Matches([string]$Line, '"([^"]*)"|(\S+)')) {
        if ($m.Groups[1].Success) { $out.Add($m.Groups[1].Value) } else { $out.Add($m.Groups[2].Value) }
    }
    return , $out.ToArray()
}

# A Go flag's value from a command line split by Split-CommandLine: -d x, --d x, -d=x.
function Get-FlagValue([string[]]$Tokens, [string]$Name) {
    for ($i = 0; $i -lt $Tokens.Count; $i++) {
        $t = $Tokens[$i]
        foreach ($p in ('-' + $Name), ('--' + $Name)) {
            if ($t -eq $p -and $i + 1 -lt $Tokens.Count) { return $Tokens[$i + 1] }
            if ($t.StartsWith($p + '=')) { return $t.Substring($p.Length + 1) }
        }
    }
    return ''
}

$ClientCorePattern = '^(mihomo|mihomo-alpha|mihomo-meta|clash|clash-meta|clash-rs|flclashcore)(-windows[a-z0-9-]*)?\.exe$'
$ClientGuiNames = @('mihomo party.exe', 'mihomo-party.exe', 'clash party.exe', 'clash-party.exe', 'flclash.exe', 'clash nyanpasu.exe', 'clash-nyanpasu.exe')
$SystemParents = @('services.exe', 'svchost.exe', 'explorer.exe', 'wininit.exe', 'cmd.exe', 'conhost.exe', 'powershell.exe', 'pwsh.exe', 'taskeng.exe', 'taskhostw.exe')

function Get-ClientName([string]$Exe) {
    $n = [IO.Path]::GetFileNameWithoutExtension([string]$Exe).ToLowerInvariant()
    if ($n -match 'clash.?party') { return 'Clash Party' }
    if ($n -match 'party') { return 'Mihomo Party' }
    if ($n -match 'flclash') { return 'FlClash' }
    if ($n -match 'nyanpasu') { return 'Clash Nyanpasu' }
    try {
        $v = (Get-Item -LiteralPath $Exe -ErrorAction Stop).VersionInfo
        if ($v.ProductName -and $v.ProductName.Trim()) { return $v.ProductName.Trim() }
    } catch { }
    return ''
}

# The TUN adapter that carries the default route: its name, or ''.
function Find-TunAdapter {
    foreach ($n in [Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces()) {
        if ([string]$n.OperationalStatus -ne 'Up') { continue }
        $d = [string]$n.Description
        if ($d -notmatch '(?i)tunnel|wintun|mihomo|meta|clash|tun') { continue }
        $r = Get-NetRoute -DestinationPrefix '0.0.0.0/0' -InterfaceAlias $n.Name -ErrorAction SilentlyContinue
        if (-not $r) { $r = Get-NetRoute -DestinationPrefix '0.0.0.0/1' -InterfaceAlias $n.Name -ErrorAction SilentlyContinue }
        if ($r) { return $n.Name }
    }
    return ''
}

# Is something an HTTP proxy at 127.0.0.1:<port>: a 204 through it.
function Test-ProxyPort([int]$Port) {
    $code = & (Join-Path $env:SystemRoot 'System32\curl.exe') -x ('http://127.0.0.1:' + $Port) -s -o NUL -w '%{http_code}' --max-time 8 'http://www.gstatic.com/generate_204' 2>$null
    return ([string]$code -match '^(204|200)$')
}

# Is a Clash API at 127.0.0.1:<port>: GET /version answers with a version, or asks for the secret.
function Test-ControllerPort([int]$Port, [string]$Secret) {
    $s = Open-ClashStream ('http:127.0.0.1:' + $Port) 1500
    if (-not $s) { return $false }
    try {
        $req = "GET /version HTTP/1.0`r`nHost: 127.0.0.1`r`n" + $(if ($Secret) { "Authorization: Bearer $Secret`r`n" } else { '' }) + "`r`n"
        $b = [Text.Encoding]::ASCII.GetBytes($req)
        $s.Write($b, 0, $b.Length)
        $s.ReadTimeout = 2000
        $buf = New-Object byte[] 4096
        $n = $s.Read($buf, 0, $buf.Length)
        $text = [Text.Encoding]::UTF8.GetString($buf, 0, [Math]::Max(0, $n))
        return ($text -match '^HTTP/1\.\d (200|401)' -and ($text -match '"version"' -or $text -match '^HTTP/1\.\d 401'))
    } catch { return $false } finally { $s.Dispose() }
}

<#
  The other client's core as it runs now: a host table (kind=client), or a string saying what is
  missing. Run elevated: a core run by a service belongs to SYSTEM, and only an administrator sees
  its program path and command line. Clash Verge's own core and ExitLock's are not "other".
#>
function Find-ClientCore {
    $procs = @(Get-CimInstance Win32_Process -ErrorAction Stop)
    $byId = @{}
    foreach ($p in $procs) { $byId[[int]$p.ProcessId] = $p }
    $cores = @($procs | Where-Object {
        $_.Name -match $ClientCorePattern -and $_.ExecutablePath -and
        -not $_.ExecutablePath.StartsWith('C:\Program Files\ExitLock\', [StringComparison]::OrdinalIgnoreCase)
    })
    if ($cores.Count -eq 0) { return 'no Clash core of another client is running' }
    # Several (a core and its alpha, a test run): the one that listens for connections.
    $core = $null; $listen = @()
    foreach ($c in $cores) {
        $ports = @(Get-NetTCPConnection -State Listen -OwningProcess $c.ProcessId -ErrorAction SilentlyContinue |
            Where-Object { $_.LocalAddress -in '127.0.0.1', '0.0.0.0', '::', '::1' } | Select-Object -ExpandProperty LocalPort -Unique)
        if ($ports.Count -gt $listen.Count -or -not $core) { $core = $c; $listen = $ports }
    }
    $h = New-CoreHost
    $h.kind = 'client'
    $exe = [string]$core.ExecutablePath
    $h.allow = @($exe)
    $h.coreproc = @([IO.Path]::GetFileNameWithoutExtension($exe))

    # The config: -f, else config.yaml in -d.
    $tokens = Split-CommandLine ([string]$core.CommandLine)
    $dir = Get-FlagValue $tokens 'd'
    $file = Get-FlagValue $tokens 'f'
    if ($file -and $dir -and -not [IO.Path]::IsPathRooted($file)) { $file = Join-Path $dir $file }
    if (-not $file -and $dir) { $file = Join-Path $dir 'config.yaml' }
    if ($file -and (Test-Path -LiteralPath $file)) { $h.config = $file }
    $text = Get-HostConfigText $h
    $pipe = Get-FlagValue $tokens 'ext-ctl-pipe'
    $http = Get-FlagValue $tokens 'ext-ctl'
    if ($pipe) { $h.controller = 'pipe:' + ($pipe -replace '^\\\\\.\\pipe\\', '') }
    elseif ($http) { $h.controller = 'http:' + ($http -replace '^0\.0\.0\.0:', '127.0.0.1:' -replace '^:', '127.0.0.1:') }

    # The proxy port: the config's, else a listener that proxies.
    foreach ($k in 'mixed-port', 'port') {
        $v = 0
        if ([int]::TryParse((Get-YamlTop $text $k), [ref]$v) -and $v -gt 0) { $h.port = $v; break }
    }
    $ctl = Get-HostController $h
    if (-not $ctl.Endpoint) {
        foreach ($p in $listen) { if ($p -ne $h.port -and (Test-ControllerPort $p $ctl.Secret)) { $h.controller = 'http:127.0.0.1:' + $p; break } }
    }
    if (-not $h.port) {
        foreach ($p in $listen) {
            if ($h.controller -eq ('http:127.0.0.1:' + $p)) { continue }
            if (Test-ProxyPort $p) { $h.port = $p; break }
        }
    }

    # The service and the window: up the parents, then the client windows known by name.
    $pid0 = [int]$core.ParentProcessId
    for ($i = 0; $i -lt 3 -and $byId.ContainsKey($pid0); $i++) {
        $p = $byId[$pid0]
        if ($SystemParents -contains ([string]$p.Name).ToLowerInvariant() -or -not $p.ExecutablePath) { break }
        $svc = @(Get-CimInstance Win32_Service -Filter ("ProcessId=" + $p.ProcessId) -ErrorAction SilentlyContinue | Select-Object -First 1)
        if ($svc.Count -gt 0) {
            if (-not $h.service) { $h.service = [string]$svc[0].Name }
        } elseif (-not $h.gui) {
            $h.gui = [string]$p.ExecutablePath
        }
        $h.allow = @($h.allow) + [string]$p.ExecutablePath
        $pid0 = [int]$p.ParentProcessId
    }
    if (-not $h.gui) {
        $g = @($procs | Where-Object { $ClientGuiNames -contains ([string]$_.Name).ToLowerInvariant() -and $_.ExecutablePath } | Select-Object -First 1)
        if ($g.Count -gt 0) { $h.gui = [string]$g[0].ExecutablePath; $h.allow = @($h.allow) + $h.gui }
    }
    if ($h.gui) { $h.guiproc = @([IO.Path]::GetFileNameWithoutExtension($h.gui)) }
    $h.allow = @($h.allow | Select-Object -Unique)

    $h.name = if ($h.gui) { Get-ClientName $h.gui } else { '' }
    if (-not $h.name) { $h.name = Get-ClientName $exe }
    if (-not $h.name -or $h.name -match '^(mihomo|clash)') { $h.name = 'Clash (' + [IO.Path]::GetFileName($exe) + ')' }
    $h.setup = '(?i)(party|flclash|nyanpasu|clash).*(setup|install)'

    $h.tun = Get-YamlTunDevice $text
    if (-not $h.tun -or -not (Get-NetAdapter -Name $h.tun -ErrorAction SilentlyContinue)) {
        $t = Find-TunAdapter
        if ($t) { $h.tun = $t }
    }
    if (-not $h.port) { return ($h.name + ': its proxy port was not found') }
    if (-not $h.tun) { return ($h.name + ': no TUN adapter is up; turn TUN (virtual adapter) on in it first') }
    return $h
}

# ---------------------------------------------------------------- the kill switch's code (wfp.cs)

# wfp.cs is compiled once instead of on every run: csc takes seconds, and the watchdog starts a
# new PowerShell every minute. The DLL sits in the admin-only guard dir and is named after the
# first 12 hex digits of wfp.cs's SHA-256 (wfp-<hash>.dll), so a changed wfp.cs gets a DLL of its
# own and an old one is never loaded for it. '' when wfp.cs cannot be read.
function Get-WfpDllPath([string]$Source, [string]$Dir = 'C:\Program Files\ExitLock') {
    try { $h = [string](Get-FileHash -LiteralPath $Source -Algorithm SHA256 -ErrorAction Stop).Hash }
    catch { return '' }
    if ($h.Length -lt 12) { return '' }
    return (Join-Path $Dir ('wfp-' + $h.Substring(0, 12).ToLowerInvariant() + '.dll'))
}
# Compiles $Source to $Dll without loading it: the C# compiler Add-Type uses (CodeDom, C# 5), but
# to a file, with its temporary files in the guard dir too. Written under a name of its own and
# then renamed, so a run that starts meanwhile never loads half a file. $true when the DLL is there.
function Build-WfpDll([string]$Source, [string]$Dll) {
    $tmp = $Dll -replace '\.dll$', ('.' + $PID + '.tmp.dll')
    try {
        $opt = New-Object 'System.Collections.Generic.Dictionary[string,string]'
        $opt['CompilerVersion'] = 'v4.0'
        $cp = [Microsoft.CSharp.CSharpCodeProvider]::new($opt)
        $p = New-Object System.CodeDom.Compiler.CompilerParameters
        $p.GenerateExecutable = $false
        $p.GenerateInMemory = $false
        $p.IncludeDebugInformation = $false
        $p.OutputAssembly = $tmp
        $p.CompilerOptions = '/optimize+'
        $p.TempFiles = New-Object System.CodeDom.Compiler.TempFileCollection((Split-Path -Parent $Dll), $false)
        [void]$p.ReferencedAssemblies.Add('System.dll')
        [void]$p.ReferencedAssemblies.Add('System.Core.dll')
        $r = $cp.CompileAssemblyFromFile($p, [string[]]@($Source))
        if ($r.Errors.HasErrors -or -not (Test-Path -LiteralPath $tmp)) { return $false }
        Move-Item -LiteralPath $tmp -Destination $Dll -Force
        return (Test-Path -LiteralPath $Dll)
    } catch {
        return $false
    } finally {
        Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue
    }
}
# Deletes the DLLs of other wfp.cs versions (and leftover temporary ones). One a running script
# still has loaded cannot be deleted: it goes at a later build.
function Remove-OldWfpDll([string]$Dir, [string]$Keep) {
    Get-ChildItem -LiteralPath $Dir -Filter 'wfp-*.dll' -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -ne $Keep } |
        ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force -ErrorAction SilentlyContinue }
}
# Loads ExitLockWfp.Guard for $Source: from its DLL in $Dir when that is there; else compiled once
# into that DLL (the DLLs of other versions deleted) and loaded from it; else compiled in memory
# as Add-Type always did. Returns how: loaded (it already was), dll, built or source. Throws only
# when wfp.cs cannot be compiled at all.
function Import-WfpGuard([string]$Source, [string]$Dir = 'C:\Program Files\ExitLock') {
    if ('ExitLockWfp.Guard' -as [type]) { return 'loaded' }
    $dll = Get-WfpDllPath $Source $Dir
    $how = 'dll'
    if ($dll -and -not (Test-Path -LiteralPath $dll)) {
        $how = 'built'
        if (-not (Build-WfpDll $Source $dll)) { $dll = '' }
    }
    if ($dll) {
        try {
            [void][Reflection.Assembly]::LoadFrom($dll)
            if ('ExitLockWfp.Guard' -as [type]) {
                if ($how -eq 'built') { Remove-OldWfpDll $Dir $dll }
                return $how
            }
        } catch { }
    }
    Add-Type -Path $Source
    return 'source'
}

# The last filters known to work: what the install or the watchdog put in place and checked
# (plan-good.txt in the guard dir). A failed change of the filters can put these back instead of
# leaving the PC without protection. Written only when it changes.
$GoodPlanFile = 'C:\Program Files\ExitLock\plan-good.txt'
function Save-GoodPlan($Plan, [string]$Path = $GoodPlanFile) {
    $lines = @(('tun=' + $Plan.TunV4), ('boot=' + $(if ($Plan.Boot) { '1' } else { '0' })))
    foreach ($c in $Plan.CorePaths) { $lines += 'core=' + $c }
    foreach ($c in $Plan.DirectPaths) { $lines += 'direct=' + $c }
    try {
        if ((Test-Path -LiteralPath $Path) -and (([IO.File]::ReadAllLines($Path, [Text.Encoding]::UTF8)) -join "`n") -ceq ($lines -join "`n")) { return }
        [IO.File]::WriteAllLines($Path, [string[]]$lines, (New-Object Text.UTF8Encoding($false)))
    } catch { }
}
# The plan in plan-good.txt, or $null (no file, unreadable, or no core program in it). Needs
# ExitLockWfp.Guard loaded.
function Read-GoodPlan([string]$Path = $GoodPlanFile) {
    if (-not (Test-Path -LiteralPath $Path)) { return $null }
    try {
        $p = New-Object ExitLockWfp.Plan
        foreach ($l in [IO.File]::ReadAllLines($Path, [Text.Encoding]::UTF8)) {
            $i = $l.IndexOf('=')
            if ($i -le 0) { continue }
            $k = $l.Substring(0, $i)
            $v = $l.Substring($i + 1)
            if ($k -eq 'tun') { $p.TunV4 = $v }
            elseif ($k -eq 'boot') { $p.Boot = ($v -eq '1') }
            elseif ($k -eq 'core') { $p.CorePaths.Add($v) }
            elseif ($k -eq 'direct') { $p.DirectPaths.Add($v) }
        }
        if ($p.CorePaths.Count -eq 0) { return $null }
        return $p
    } catch { return $null }
}
