# Renders the README screenshots into docs\images\ui-*.png from sample data:
#   powershell -NoProfile -ExecutionPolicy Bypass -File app\screenshots.ps1
#   powershell -NoProfile -ExecutionPolicy Bypass -File app\screenshots.ps1 -Language en   (ui-*.en.png, README.en.md)
# It builds a release folder under %TEMP% first (antivirus may box in programs run from the
# Desktop), then runs ExitLock.exe --preview-* there. The previews use example nodes and
# documentation IP ranges; nothing talks to Clash, the kill switch or the network.
# The language is set for the previews only (EXITLOCK_LANG); the one saved in Settings is left alone.
param(
    [string]$OutDir = (Join-Path (Split-Path $PSScriptRoot -Parent) 'docs\images'),
    [ValidateSet('zh', 'en')][string]$Language = 'zh'
)
$ErrorActionPreference = 'Stop'
$env:EXITLOCK_LANG = $Language
$suffix = if ($Language -eq 'en') { '.en.png' } else { '.png' }

$work = Join-Path $env:TEMP 'exitlock-shots'
if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
# The previews never start the core: the build leaves it out (no download).
& (Join-Path $PSScriptRoot 'build.ps1') -OutDir $work -NoZip -NoCore | Out-Null
$exe = Join-Path $work 'ExitLock\ExitLock.exe'

function Q([string]$s) { '"' + $s + '"' }

function Invoke-Preview([string[]]$a) {
    $p = Start-Process -FilePath $exe -ArgumentList $a -PassThru
    if (-not $p.WaitForExit(60000)) { $p.Kill(); throw "timeout: $a" }
    if ($p.ExitCode -ne 0) { throw "exit $($p.ExitCode): $a" }
}

$sampleIn = Join-Path $work 'sample.txt'
Set-Content -LiteralPath $sampleIn -Encoding UTF8 -Value @(
    'mode=chain',
    'jump=hysteria2://example-password@hy.example.com:443/?sni=hy.example.com#HY2-Tokyo',
    'jump=trojan://example@203.0.113.10:443?sni=t.example.com#Trojan-HK',
    'residential=192.0.2.5:1080:user1:example'
)
$sampleYaml = Join-Path $work 'sample.yaml'
Invoke-Preview @('--make-profile', (Q $sampleIn), (Q $sampleYaml))

# The node manager: route in use, a jump picked for after the save, and 测速 results.
$ops = Join-Path $work 'ops.txt'
Set-Content -LiteralPath $ops -Encoding UTF8 -Value @(
    'add-exit=198.51.100.77:1080:user2:example',
    'now=ResidentialSOCKS5',
    'jump-now=HY2-Tokyo',
    'use-jump=Trojan-HK',
    'delay=HY2-Tokyo:182',
    'delay=Trojan-HK:236',
    'delay=ResidentialSOCKS5:412'
)

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
Invoke-Preview @('--preview-status', (Q (Join-Path $OutDir ('ui-main' + $suffix))), 'good', '1140x1200')
Invoke-Preview @('--preview-nodes', (Q $sampleYaml), (Q (Join-Path $OutDir ('ui-nodes' + $suffix))), (Q $ops))
Invoke-Preview @('--preview-wizard', '2', (Q (Join-Path $OutDir ('ui-wizard' + $suffix))))
Invoke-Preview @('--preview-status', (Q (Join-Path $OutDir ('ui-accept' + $suffix))), 'good', '1140x760', 'accept')
# Leak guards with the location on (Windows and Chrome) and its Turn off location button.
Invoke-Preview @('--preview-status', (Q (Join-Path $OutDir ('ui-location' + $suffix))), 'location', '1140x1260')
# Leak guards with Chrome's WebRTC policy missing and its Fix browser settings button.
Invoke-Preview @('--preview-status', (Q (Join-Path $OutDir ('ui-browsers' + $suffix))), 'browsersmissing', '1140x1260')
Remove-Item -LiteralPath $work -Recurse -Force
foreach ($n in 'ui-main', 'ui-nodes', 'ui-wizard', 'ui-accept', 'ui-location', 'ui-browsers') {
    $f = Get-Item -LiteralPath (Join-Path $OutDir ($n + $suffix))
    Write-Host ($f.Name + '  ' + $f.Length)
}
