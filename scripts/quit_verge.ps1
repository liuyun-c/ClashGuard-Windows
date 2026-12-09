<#
.SYNOPSIS
  Turn off and quit (the tray's quit dialog): turns ClashGuard's protection off, then quits Clash Verge and makes sure its
  proxy no longer carries this PC's traffic, so every program goes online directly.

.DESCRIPTION
  1. Runs off.ps1 (the guard dir's copy). If that fails, Clash Verge is left alone (exit 1).
  2. Asks the Clash Verge window process to close the way Windows does at sign-out (Restart
     Manager, never forced): Clash Verge then stops its core through its service itself, as its
     tray menu's Quit does. Still there 10 s later, it is ended.
  3. A core left running: one under the Clash Verge service gets its TUN turned off through the
     core API (the service starts a killed core again at once, and keeps it if the service is
     stopped; Clash Verge starts a fresh core when it is opened); one the service does not run
     is ended. The service itself is never stopped: Clash Verge needs it the next time.
  4. A system proxy or PAC pointing at this PC (127.0.0.1) is cleared.
  Exit 0: direct. 1: protection was not turned off. 4: protection is off, but Clash Verge's
  virtual adapter is still up (traffic still goes through the proxy).

  -DryRun (no administrator needed) changes nothing: it says what each step would do, and
  checks that the core API answers (GET /version).
#>
param(
    [string]$OffScript = 'C:\Program Files\ClashGuard\off.ps1',
    # The signed-in user's AppData\Roaming and SID (the tray passes them: an elevated run may
    # see an administrator's): the core API secret and the system proxy are that user's.
    [string]$UserAppData = $env:APPDATA,
    [string]$UserSid = '',
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
# ClashGuard's own core or another client's (core-host.txt, corehost.ps1 in the guard dir or next
# to this script); $null: Clash Verge.
$coreHost = $null
foreach ($d in (Split-Path -Parent $OffScript), $PSScriptRoot) {
    $hostScript = Join-Path $d 'corehost.ps1'
    if (Test-Path -LiteralPath $hostScript) { . $hostScript; $coreHost = Read-CoreHost; break }
}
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
$tunCfg = Join-Path $UserAppData 'io.github.clash-verge-rev.clash-verge-rev\clash-verge.yaml'
function Log($m) { Write-Host ((Get-Date -Format 'HH:mm:ss') + ' ' + $m) }

$coreNames = @('verge-mihomo', 'verge-mihomo-alpha')

# What to do with the cores still running once the window process is gone: nothing; turn their
# TUN off (a core the Clash Verge service runs: it would start a killed one again); or end
# them (no service parent: nothing starts them again).
function Get-CoreStep([object[]]$Cores, [string[]]$ServicePids) {
    if ($Cores.Count -eq 0) { return 'none' }
    foreach ($c in $Cores) { if ($ServicePids -contains [string]$c.Parent) { return 'tunoff' } }
    return 'kill'
}

# A proxy server or PAC address on this PC (127.x, localhost, ::1): Clash Verge's.
function Test-Loopback([string]$Value) {
    return $Value -match '(?i)(^|[=;/\s])(127\.\d{1,3}\.\d{1,3}\.\d{1,3}|localhost|\[::1\])(:\d+)?($|[;/\s])'
}

function Wait-Until([scriptblock]$Done, [int]$Seconds) {
    $end = (Get-Date).AddSeconds($Seconds)
    while ($true) {
        if (& $Done) { return $true }
        if ((Get-Date) -ge $end) { return $false }
        Start-Sleep -Milliseconds 500
    }
}

function Get-Gui { return @(Get-Process -Name 'clash-verge' -ErrorAction SilentlyContinue) }

function Get-Cores {
    return @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue |
        Where-Object { $coreNames -contains [IO.Path]::GetFileNameWithoutExtension([string]$_.Name) } |
        ForEach-Object { [pscustomobject]@{ Pid = [int]$_.ProcessId; Parent = [int]$_.ParentProcessId } })
}

function Get-ServicePids {
    return @(Get-CimInstance Win32_Process -Filter "Name='clash-verge-service.exe'" -ErrorAction SilentlyContinue |
        ForEach-Object { [string]$_.ProcessId })
}

function Test-TunUp {
    $a = Get-NetAdapter -Name (Get-TunName $tunCfg) -ErrorAction SilentlyContinue
    return [bool]($a -and $a.Status -eq 'Up')
}

# One request to the core API over its named pipe (as the tray app does). Returns the HTTP
# status as an int, or why there was none as a string.
function Invoke-CoreApi([string]$Method, [string]$Path, [string]$Body) {
    $t = ''
    $cfg = Join-Path $UserAppData 'io.github.clash-verge-rev.clash-verge-rev\clash-verge.yaml'
    try { if (Test-Path -LiteralPath $cfg) { $t = [IO.File]::ReadAllText($cfg, [Text.Encoding]::UTF8) } } catch { }
    $secret = [regex]::Match($t, '(?m)^secret:\s*["'']?([^"''\r\n]*?)["'']?\s*$').Groups[1].Value.Trim()
    # The service-run core listens on verge-mihomo-production-<hash>, not the name in the config.
    $pipe = ''
    try {
        $pipe = @([IO.Directory]::GetFiles('\\.\pipe\') | ForEach-Object { [IO.Path]::GetFileName($_) } |
            Where-Object { $_ -like 'verge-mihomo*' }) | Select-Object -First 1
    } catch { }
    if (-not $pipe) { $pipe = [regex]::Match($t, '(?m)^external-controller-pipe:\s*["'']?\\\\\.\\pipe\\([^"''\r\n]+?)["'']?\s*$').Groups[1].Value.Trim() }
    if (-not $pipe) { return 'no core API pipe' }
    $c = New-Object IO.Pipes.NamedPipeClientStream('.', $pipe, [IO.Pipes.PipeDirection]::InOut)
    try {
        $c.Connect(3000)
        $bb = [Text.Encoding]::UTF8.GetBytes($Body)
        # HTTP/1.0: no chunked encoding, the core closes when done.
        $head = $Method + ' ' + $Path + " HTTP/1.0`r`nHost: localhost`r`n" +
            $(if ($secret) { 'Authorization: Bearer ' + $secret + "`r`n" } else { '' }) +
            $(if ($bb.Length -gt 0) { "Content-Type: application/json`r`nContent-Length: " + $bb.Length + "`r`n" } else { '' }) + "`r`n"
        $hb = [Text.Encoding]::UTF8.GetBytes($head)
        $c.Write($hb, 0, $hb.Length)
        if ($bb.Length -gt 0) { $c.Write($bb, 0, $bb.Length) }
        $c.Flush()
        $ms = New-Object IO.MemoryStream
        if (-not $c.CopyToAsync($ms).Wait(8000)) { return 'no answer from the core API' }
        $m = [regex]::Match([Text.Encoding]::UTF8.GetString($ms.ToArray()), '^HTTP/\d\.\d (\d{3})')
        if (-not $m.Success) { return 'no answer from the core API' }
        return [int]$m.Groups[1].Value
    } catch {
        return ('core API: ' + $_.Exception.Message)
    } finally {
        $c.Dispose()
    }
}

$native = @'
using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
namespace ClashGuardQuit {
public static class Rm {
    [StructLayout(LayoutKind.Sequential)] struct FILETIME { public uint Low; public uint High; }
    [StructLayout(LayoutKind.Sequential)] struct RM_UNIQUE_PROCESS { public int Pid; public FILETIME Start; }
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] static extern int RmStartSession(out uint h, int flags, StringBuilder key);
    [DllImport("rstrtmgr.dll")] static extern int RmEndSession(uint h);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] static extern int RmRegisterResources(uint h, uint nFiles, string[] files, uint nApps, [In] RM_UNIQUE_PROCESS[] apps, uint nServices, string[] services);
    [DllImport("rstrtmgr.dll")] static extern int RmShutdown(uint h, uint flags, IntPtr callback);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetProcessTimes(IntPtr h, out FILETIME created, out FILETIME exited, out FILETIME kernel, out FILETIME user);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("wininet.dll", SetLastError = true)] static extern bool InternetSetOption(IntPtr h, int option, IntPtr buffer, int length);

    /// Asks a process to close as Windows does at sign-out (WM_QUERYENDSESSION, WM_ENDSESSION),
    /// never forcing it. Returns the Restart Manager's result (0: it closed), -1 when the process
    /// cannot be opened, -2 when there is no result within timeoutMs.
    public static int Close(int pid, int timeoutMs) {
        IntPtr p = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (p == IntPtr.Zero) return -1;
        FILETIME created, exited, kernel, user;
        bool ok = GetProcessTimes(p, out created, out exited, out kernel, out user);
        CloseHandle(p);
        if (!ok) return -1;
        int result = -2;
        Thread t = new Thread(() => {
            uint h;
            int r = RmStartSession(out h, 0, new StringBuilder(64));
            if (r != 0) { result = r; return; }
            try {
                RM_UNIQUE_PROCESS[] apps = { new RM_UNIQUE_PROCESS { Pid = pid, Start = created } };
                r = RmRegisterResources(h, 0, null, 1, apps, 0, null);
                if (r == 0) r = RmShutdown(h, 0, IntPtr.Zero);
                result = r;
            } finally { RmEndSession(h); }
        });
        t.IsBackground = true;
        t.Start();
        t.Join(timeoutMs);
        return result;
    }

    /// Tells running programs that the proxy settings changed.
    public static void ProxyChanged() {
        InternetSetOption(IntPtr.Zero, 39, IntPtr.Zero, 0); // INTERNET_OPTION_SETTINGS_CHANGED
        InternetSetOption(IntPtr.Zero, 37, IntPtr.Zero, 0); // INTERNET_OPTION_REFRESH
    }
}
}
'@

function Clear-LoopbackProxy {
    $key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings'
    if ($UserSid -and (Test-Path -LiteralPath ('Registry::HKEY_USERS\' + $UserSid))) {
        $key = 'Registry::HKEY_USERS\' + $UserSid + '\Software\Microsoft\Windows\CurrentVersion\Internet Settings'
    }
    $is = Get-ItemProperty -LiteralPath $key -ErrorAction SilentlyContinue
    if (-not $is) { Log 'system proxy: settings not found'; return }
    $found = @()
    $proxyOn = $is.ProxyEnable -eq 1 -and (Test-Loopback ([string]$is.ProxyServer))
    $pac = [string]$is.AutoConfigURL
    if ($proxyOn) { $found += ('proxy ' + $is.ProxyServer) }
    if ($pac -and (Test-Loopback $pac)) { $found += ('PAC ' + $pac) } else { $pac = '' }
    if ($found.Count -eq 0) { Log 'system proxy: not set to this PC'; return }
    if ($DryRun) { Log ('system proxy points at this PC, would clear: ' + ($found -join ', ')); return }
    if ($proxyOn) { Set-ItemProperty -LiteralPath $key -Name ProxyEnable -Value 0 }
    if ($pac) { Remove-ItemProperty -LiteralPath $key -Name AutoConfigURL -ErrorAction SilentlyContinue }
    try { [ClashGuardQuit.Rm]::ProxyChanged() } catch { }
    Log ('system proxy pointed at this PC, cleared: ' + ($found -join ', '))
}

try {
    Add-Type -TypeDefinition $native -Language CSharp
} catch {
    if ($_.Exception.Message -notmatch 'already exists') { Log ('WARN: Restart Manager helper not loaded: ' + $_.Exception.Message) }
}

Log ('turn off and quit Clash Verge start' + $(if ($DryRun) { ' (dry run: nothing changes)' } else { '' }))

# 1. Protection off first: with the filters on and the proxy gone, nothing would get online.
if ($DryRun) {
    Log ('would run ' + $OffScript + $(if (Test-Path -LiteralPath $OffScript) { '' } else { ' (missing)' }))
} else {
    $admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if (-not $admin) { Log 'FAIL: needs administrator rights'; exit 1 }
    if (-not (Test-Path -LiteralPath $OffScript)) { Log ('FAIL: ' + $OffScript + ' missing; Clash Verge left running'); exit 1 }
    $global:LASTEXITCODE = 0
    try {
        & $OffScript
    } catch {
        Log ('FAIL: turning protection off stopped: ' + $_.Exception.Message + '; Clash Verge left running')
        exit 1
    }
    if ($LASTEXITCODE -ne 0) { Log ('FAIL: protection was not turned off (exit ' + $LASTEXITCODE + '); Clash Verge left running'); exit 1 }
}

# 1b. Another core: ClashGuard's own stops with its task (Windows starts it again at the next
#     start-up); another client's window and core are ended.
if ($coreHost) {
    if ($DryRun) {
        Log ('would stop ' + $coreHost.name + ' (' + (@($coreHost.guiproc) + @($coreHost.coreproc) -join ', ') + ')')
    } else {
        if ($coreHost.task) { try { Stop-ScheduledTask -TaskName $coreHost.task -ErrorAction Stop; Log ('task ' + $coreHost.task + ' stopped') } catch { Log ('WARN: task not stopped: ' + $_.Exception.Message) } }
        $names = @(@($coreHost.guiproc) + @($coreHost.coreproc) | Where-Object { $_ })
        foreach ($p in @(Get-Process -Name $names -ErrorAction SilentlyContinue)) {
            try { Stop-Process -Id $p.Id -Force -ErrorAction Stop; Log ('ended ' + $p.ProcessName + ' (' + $p.Id + ')') } catch { Log ('WARN: ' + $p.ProcessName + ' not ended: ' + $_.Exception.Message) }
        }
        [void](Wait-Until { -not (Test-TunUp) } 10)
    }
    try { Clear-LoopbackProxy } catch { Log ('WARN: system proxy not checked: ' + $_.Exception.Message) }
    if ($DryRun) { Log 'dry run done'; exit 0 }
    if (Test-TunUp) { Log ('FAIL: protection is off, but the virtual adapter of ' + $coreHost.name + ' is still up'); exit 4 }
    Log ($coreHost.name + ' stopped: this PC goes online directly')
    exit 0
}

# 2. The window process: closed the way sign-out closes it, so Clash Verge stops its own core.
$gui = Get-Gui
if ($gui.Count -eq 0) {
    Log 'Clash Verge window: not running'
} elseif ($DryRun) {
    Log ('Clash Verge window: running (pid ' + (($gui | ForEach-Object { $_.Id }) -join ', ') + '), would ask it to close')
} else {
    foreach ($p in $gui) {
        $r = -1
        try { $r = [ClashGuardQuit.Rm]::Close($p.Id, 20000) } catch { }
        Log ('asked Clash Verge (pid ' + $p.Id + ') to close: ' + $(if ($r -eq 0) { 'closed' } elseif ($r -eq -2) { 'no answer' } else { 'result ' + $r }))
    }
    if (Wait-Until { (Get-Gui).Count -eq 0 } 10) {
        Log 'Clash Verge window closed'
    } else {
        Get-Gui | Stop-Process -Force -ErrorAction SilentlyContinue
        if (-not (Wait-Until { (Get-Gui).Count -eq 0 } 5)) { Log 'FAIL: the Clash Verge window process could not be ended'; exit 4 }
        Log 'Clash Verge window process ended'
    }
    # Its own cleanup stops the core and the TUN with it.
    [void](Wait-Until { (Get-Cores).Count -eq 0 -and -not (Test-TunUp) } 8)
}

# 3. A core still running.
$cores = Get-Cores
$step = Get-CoreStep $cores (Get-ServicePids)
switch ($step) {
    'none' { Log 'Clash Verge core: not running' }
    'kill' {
        if ($DryRun) { Log ('Clash Verge core: ' + $cores.Count + ' running without the service, would end it') }
        else {
            $cores | ForEach-Object { Stop-Process -Id $_.Pid -Force -ErrorAction SilentlyContinue }
            Log ('Clash Verge core ended (' + $cores.Count + ', not run by its service)')
        }
    }
    'tunoff' {
        if ($DryRun) {
            Log ('Clash Verge core: running under its service, would turn its TUN off; core API GET /version: ' + (Invoke-CoreApi 'GET' '/version' ''))
        } else {
            $r = Invoke-CoreApi 'PATCH' '/configs' '{"tun":{"enable":false}}'
            Log ('Clash Verge core still running under its service: TUN off through the core API: ' + $r)
        }
    }
}

# 4. Nothing on this PC proxies now: a system proxy pointing here would leave browsers offline
#    (or still on the proxy, while the core runs).
try { Clear-LoopbackProxy } catch { Log ('WARN: system proxy not checked: ' + $_.Exception.Message) }

if ($DryRun) {
    Log ('virtual adapter (Meta): ' + $(if (Test-TunUp) { 'up' } else { 'not up' }))
    Log 'dry run done'
    exit 0
}

# 5. Direct now?
if (-not (Wait-Until { -not (Test-TunUp) } 10)) {
    Log 'FAIL: the Clash Verge virtual adapter (Meta) is still up, so traffic still goes through Clash Verge. Open Clash Verge and choose Quit in its tray menu.'
    exit 4
}
$code = ''
try { $code = & "$env:SystemRoot\System32\curl.exe" --noproxy '*' -s -o NUL -w '%{http_code}' --max-time 8 http://www.baidu.com } catch { }
if ($code -match '^[23]\d\d$') { Log ('direct check: http=' + $code) }
else { Log ('WARN: direct check got no answer yet (http=' + $code + '); give the network a few seconds') }
Log 'turn off and quit OK: protection off, Clash Verge quit, this PC goes online directly'
exit 0
