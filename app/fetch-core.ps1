# The built-in core: a pinned mihomo release (https://github.com/MetaCubeX/mihomo, GPL-3.0),
# checked against its SHA-256 and put in <OutDir> as clashguard-mihomo.exe with the license and
# where its source is. build.ps1 puts it in the release folder's core\ (and the arm64 build in
# core\arm64\, for Windows on ARM: the TUN driver must match the CPU); CI tests the profiles with it.
#   powershell -NoProfile -ExecutionPolicy Bypass -File app\fetch-core.ps1 -OutDir <dir> [-Arch arm64]
# Downloads are cached in %LOCALAPPDATA%\ClashGuard-build; HTTPS_PROXY is used when set.
param(
    [Parameter(Mandatory = $true)][string]$OutDir,
    [ValidateSet('amd64', 'arm64')][string]$Arch = 'amd64'
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$Version = 'v1.19.34'
$Build = @{ amd64 = 'windows-amd64-compatible'; arm64 = 'windows-arm64' }[$Arch]
$ZipName = "mihomo-$Build-$Version.zip"
$ZipSha256 = @{
    amd64 = 'cd6738d4648cc1a5f48049a1343b697ab510889d648f045c5c780fc1ab443a79'
    arm64 = '076cb04a21377675bcf009b8d1dd83006ce2464aa537e37bce1faf6d3504f554'
}[$Arch]
$LicenseSha256 = '3972dc9744f6499f0f9b2dbf76696f2ae7ad8af9b23dde66d6af86c9dfb36986'
$Source = 'https://github.com/MetaCubeX/mihomo'

[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
$cache = Join-Path $env:LOCALAPPDATA 'ClashGuard-build'
New-Item -ItemType Directory -Force -Path $cache, $OutDir | Out-Null

function Get-Pinned([string]$Url, [string]$File, [string]$Sha256) {
    if ((Test-Path -LiteralPath $File) -and (Get-FileHash -LiteralPath $File -Algorithm SHA256).Hash -eq $Sha256) { return }
    $req = @{ Uri = $Url; OutFile = $File; UseBasicParsing = $true }
    if ($env:HTTPS_PROXY) { $req.Proxy = $env:HTTPS_PROXY }
    Invoke-WebRequest @req
    $got = (Get-FileHash -LiteralPath $File -Algorithm SHA256).Hash
    if ($got -ne $Sha256) {
        Remove-Item -LiteralPath $File -Force
        throw "$Url : SHA-256 $got, expected $Sha256"
    }
}

$zip = Join-Path $cache $ZipName
Get-Pinned "$Source/releases/download/$Version/$ZipName" $zip $ZipSha256
$license = Join-Path $cache "mihomo-LICENSE-$Version.txt"
Get-Pinned "https://raw.githubusercontent.com/MetaCubeX/mihomo/$Version/LICENSE" $license $LicenseSha256

$tmp = Join-Path $cache ('unpack-' + $Version + '-' + $Arch)
if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Recurse -Force }
Expand-Archive -LiteralPath $zip -DestinationPath $tmp
$exe = @(Get-ChildItem -LiteralPath $tmp -Filter '*.exe' -File)
if ($exe.Count -ne 1) { throw "$ZipName : expected one program, found $($exe.Count)" }
$dst = Join-Path $OutDir 'clashguard-mihomo.exe'
Copy-Item -LiteralPath $exe[0].FullName -Destination $dst -Force
Remove-Item -LiteralPath $tmp -Recurse -Force
Copy-Item -LiteralPath $license -Destination (Join-Path $OutDir 'LICENSE-mihomo.txt') -Force
@(
    "clashguard-mihomo.exe is mihomo $Version ($Build), unchanged, renamed so it is told apart from other clients' cores.",
    "License: GNU General Public License v3.0 (LICENSE-mihomo.txt).",
    "Source code: $Source/tree/$Version",
    "Binary: $Source/releases/download/$Version/$ZipName (SHA-256 $($ZipSha256.ToLowerInvariant()))"
) | Set-Content -LiteralPath (Join-Path $OutDir 'mihomo-source.txt') -Encoding ASCII

# The program's CPU (PE header): an arm64 core cannot run on the x64 build machine to say its version.
$pe = [IO.File]::ReadAllBytes($dst)
$machine = [BitConverter]::ToUInt16($pe, [BitConverter]::ToInt32($pe, 0x3C) + 4)
$want = @{ amd64 = 0x8664; arm64 = 0xAA64 }[$Arch]
if ($machine -ne $want) { throw ('clashguard-mihomo.exe is for machine 0x{0:X4}, expected 0x{1:X4} ({2})' -f $machine, $want, $Arch) }
if ($Arch -eq 'amd64') {
    $v = (& $dst -v 2>&1 | Out-String).Trim()
    if ($v -notmatch [regex]::Escape($Version)) { throw "clashguard-mihomo.exe -v: $v" }
}
Write-Host ('core: ' + $dst + ' (' + $Version + ', ' + $Arch + ')')
