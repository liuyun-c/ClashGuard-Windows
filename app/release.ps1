<#
  Releases ExitLock in one go, on the maintainer's own Windows PC, from their clone of the repo.

    powershell -NoProfile -ExecutionPolicy Bypass -File app\release.ps1 -DryRun   # checks only; tags and publishes nothing
    powershell -NoProfile -ExecutionPolicy Bypass -File app\release.ps1           # the release (asks before publishing)
    powershell -NoProfile -ExecutionPolicy Bypass -File app\release.ps1 -Yes      # ... without asking
    powershell -NoProfile -ExecutionPolicy Bypass -File app\release.ps1 -Resume -Tag v0.13.2
                                              # after a stop once the tag was pushed: from waiting for CI on

  The version is <Version> in app\ExitLock.csproj; the tag is v<Version>. Steps:
    1. Checks: git and gh are there and gh is signed in; on main, nothing uncommitted, the same commit
       as origin/main (after a fetch); the tag exists neither here nor on GitHub, nor does a release
       for it; the version is newer than the latest published release; the signing key is there
       (sign-release.ps1's); the build workflow's run for this commit on main passed (waits while it runs).
    2. git tag v<Version> and push it. CI (.github/workflows/build.yml) builds the zip for the tag
       and attaches it to a draft release "ExitLock v<Version>".
    3. Waits for that run (every -PollSeconds, at most -TimeoutMinutes) and for the draft with the zip.
    4. app\sign-release.ps1 -Tag v<Version>: downloads the zip, signs it, uploads <zip>.sig.
    5. Checks that the .sig is on the draft, shows what will be published and asks (-Yes: does not ask).
    6. Publishes the draft as the latest release.

  GitHub is reached through the GitHub CLI (gh), as sign-release.ps1 does.
#>
param(
    # Run the checks and say what would happen; no tag, no upload, no publishing.
    [switch]$DryRun,
    # Publish without asking.
    [switch]$Yes,
    # Continue a release whose tag is already pushed: wait for CI, sign, publish.
    [switch]$Resume,
    # With -Resume: the tag to continue (default: v<Version> from app\ExitLock.csproj).
    [string]$Tag,
    # The signing key, passed on to sign-release.ps1 (default: its own default).
    [string]$KeyFile,
    [int]$TimeoutMinutes = 40,
    [int]$PollSeconds = 20
)
$ErrorActionPreference = 'Stop'

# ------------------------------------------------------------ pure pieces (app\test.ps1 runs these)

# The version in ExitLock.csproj's <Version> element ("0.13.2"); throws unless there is exactly one.
function Get-CsprojVersion([string]$Text) {
    $m = [regex]::Matches($Text, '<Version>\s*([^<]*?)\s*</Version>')
    if ($m.Count -ne 1) { throw ('expected one <Version> in app\ExitLock.csproj, found ' + $m.Count) }
    $v = $m[0].Groups[1].Value
    if ($v -notmatch '^\d+\.\d+\.\d+$') { throw ('<Version> in app\ExitLock.csproj should look like 0.13.2, not ' + $v) }
    return $v
}

# A release tag as CI and sign-release.ps1 take it: v0.13.2.
function Test-ReleaseTag([string]$Tag) {
    return $Tag -match '^v\d+\.\d+\.\d+$'
}

# owner/repo from a GitHub remote URL (https or ssh); $null for anything else.
function Get-GitHubRepo([string]$Url) {
    $m = [regex]::Match(('' + $Url).Trim(), '^(?:https://github\.com/|git@github\.com:|ssh://git@github\.com/)([A-Za-z0-9_.-]+)/([A-Za-z0-9_.-]+?)(?:\.git)?/?$')
    if (-not $m.Success) { return $null }
    return $m.Groups[1].Value + '/' + $m.Groups[2].Value
}

# A workflow run (as the Actions API gives it) in one word: none, running, success or failed.
function Get-RunState($Run) {
    if ($null -eq $Run) { return 'none' }
    if ($Run.status -ne 'completed') { return 'running' }
    if ($Run.conclusion -eq 'success') { return 'success' }
    return 'failed'
}

# The release's asset of that name, once fully uploaded; $null otherwise.
function Find-ReleaseAsset($Release, [string]$Name) {
    if ($null -eq $Release) { return $null }
    foreach ($a in @($Release.assets)) {
        if ($null -ne $a -and $a.name -eq $Name -and $a.state -eq 'uploaded') { return $a }
    }
    return $null
}

# True when $Version (0.13.2) is newer than the latest release's tag (v0.13.1), or there is none.
function Test-NewerVersion([string]$Version, [string]$LatestTag) {
    if (-not $LatestTag) { return $true }
    try { return ([version]$Version) -gt ([version]$LatestTag.TrimStart('v')) } catch { return $false }
}

# ------------------------------------------------------------ git, gh

$repoRoot = Split-Path $PSScriptRoot -Parent
$signer = Join-Path $PSScriptRoot 'sign-release.ps1'
$csproj = Join-Path $PSScriptRoot 'ExitLock.csproj'
$script:repo = $null
# What has happened so far, for the message when something fails.
$state = @{ Tag = $null; Sha = $null; Tagged = $false; RunUrl = $null; RunState = $null; Published = $false }

function Write-Step([string]$Message) {
    Write-Host ('[' + (Get-Date -Format 'HH:mm:ss') + '] ' + $Message)
}

function Format-Elapsed([datetime]$Since) {
    $t = (Get-Date) - $Since
    return ('{0}m{1:00}s' -f [int][math]::Floor($t.TotalMinutes), $t.Seconds)
}

function Format-Size([long]$Bytes) {
    return ('{0:0.0} MB' -f ($Bytes / 1MB))
}

# Runs a program; its stdout and stderr come back as text, with its exit code. Nothing is shown.
function Invoke-Native([string]$Exe, [string[]]$Arguments) {
    $ErrorActionPreference = 'Continue'
    $out = New-Object System.Collections.Generic.List[string]
    $err = New-Object System.Collections.Generic.List[string]
    $global:LASTEXITCODE = 0
    & $Exe @Arguments 2>&1 | ForEach-Object {
        if ($_ -is [System.Management.Automation.ErrorRecord]) { $err.Add($_.ToString()) } else { $out.Add([string]$_) }
    }
    return New-Object PSObject -Property @{ Code = $LASTEXITCODE; Out = ($out -join "`n").Trim(); Err = ($err -join "`n").Trim() }
}

function Invoke-Git([string[]]$Arguments) {
    return Invoke-Native 'git' (@('-C', $repoRoot) + $Arguments)
}

# gh api <path> ... as an object; throws with gh's message on failure. -AllowNotFound: $null for a 404.
function Invoke-GhApi([string[]]$Arguments, [switch]$AllowNotFound) {
    $r = Invoke-Native 'gh' (@('api') + $Arguments)
    if ($r.Code -ne 0) {
        if ($AllowNotFound -and ($r.Err -match 'HTTP 404' -or $r.Out -match '"Not Found"')) { return $null }
        throw ('gh api ' + ($Arguments -join ' ') + ' failed: ' + $(if ($r.Err) { $r.Err } else { $r.Out }))
    }
    if (-not $r.Out) { return $null }
    return ConvertFrom-Json -InputObject $r.Out
}

# The release (draft or published) for a tag; $null when there is none. Drafts are listed only to
# people who can push, which is why the list is read rather than releases/tags/<tag>.
function Get-Release([string]$ReleaseTag) {
    $list = Invoke-GhApi @("repos/$script:repo/releases?per_page=100")
    $found = @()
    foreach ($r in $list) { if ($r.tag_name -eq $ReleaseTag) { $found += $r } }
    if ($found.Count -gt 1) { throw ("there are " + $found.Count + " releases for $ReleaseTag on GitHub; delete the extra ones first") }
    if ($found.Count -eq 1) { return $found[0] }
    return $null
}

# The newest run of the build workflow for a commit pushed to a branch or tag; $null when none yet.
function Get-CiRun([string]$Sha, [string]$Ref) {
    $o = Invoke-GhApi @("repos/$script:repo/actions/workflows/build.yml/runs?head_sha=$Sha&per_page=30")
    if ($null -eq $o) { return $null }
    foreach ($run in $o.workflow_runs) {
        if ($run.event -eq 'push' -and $run.head_branch -eq $Ref) { return $run }
    }
    return $null
}

# Waits for the build run of $Sha on $Ref to pass; throws when it fails, does not show up or takes too
# long. -NoWait (dry run): returns at once, whatever the state, unless it failed.
function Wait-CiRun([string]$Sha, [string]$Ref, [switch]$NoWait, [switch]$Track) {
    $since = Get-Date
    $deadline = $since.AddMinutes($TimeoutMinutes)
    $shown = $false
    while ($true) {
        $run = Get-CiRun $Sha $Ref
        $s = Get-RunState $run
        if ($Track) {
            $state.RunState = $s
            if ($run) { $state.RunUrl = $run.html_url }
        }
        $what = 'CI (build) for ' + $Ref + ' ' + $Sha.Substring(0, 7)
        if ($s -eq 'success') { Write-Step ($what + ': passed  ' + $run.html_url); return $run }
        if ($s -eq 'failed') { throw ($what + ' ended "' + $run.conclusion + '": ' + $run.html_url) }
        if ($NoWait) {
            if ($s -eq 'none') { Write-Step ($what + ': no run yet (a real release waits for it)') }
            else { Write-Step ($what + ': ' + $run.status + ' (a real release waits for it)  ' + $run.html_url) }
            return $run
        }
        if ($s -eq 'none' -and ((Get-Date) - $since).TotalMinutes -ge 5) {
            throw ($what + ': no run of .github/workflows/build.yml after 5 minutes (was the push skipped by CI?)')
        }
        if ((Get-Date) -gt $deadline) {
            throw ($what + ': still ' + $(if ($run) { $run.status } else { 'not started' }) + ' after ' + $TimeoutMinutes + ' minutes' + $(if ($run) { '  ' + $run.html_url } else { '' }))
        }
        $line = $what + ': ' + $(if ($run) { $run.status } else { 'waiting for the run to start' }) + ', ' + (Format-Elapsed $since)
        if ($run -and -not $shown) { $line += '  ' + $run.html_url; $shown = $true }
        Write-Step $line
        Start-Sleep -Seconds $PollSeconds
    }
}

# Waits (a few polls) for the draft release with the zip, which CI's last step makes.
function Wait-Draft([string]$ReleaseTag) {
    $zipName = "ExitLock-$ReleaseTag.zip"
    for ($i = 1; ; $i++) {
        $rel = Get-Release $ReleaseTag
        if ($rel -and -not $rel.draft) { return $rel }
        if ($rel -and (Find-ReleaseAsset $rel $zipName)) { Write-Step ('draft release with ' + $zipName + ': ' + $rel.html_url); return $rel }
        if ($i -ge 6) {
            if ($rel) { throw ("the draft release for $ReleaseTag has no uploaded $zipName (" + $rel.html_url + ')') }
            throw ("CI passed but there is no release for $ReleaseTag (its step 'Upload the zip to the release' should have made a draft)")
        }
        Write-Step ('waiting for the draft release with ' + $zipName)
        Start-Sleep -Seconds $PollSeconds
    }
}

function Write-State {
    if (-not $state.Tagged) { return }
    $t = $state.Tag
    Write-Host ''
    Write-Host 'Where things are now:'
    Write-Host ("  tag $t is pushed to origin" + $(if ($state.Sha) { ' (commit ' + $state.Sha.Substring(0, 7) + ')' } else { '' }))
    Write-Host ('  CI run for the tag: ' + $(if ($state.RunUrl) { $state.RunState + '  ' + $state.RunUrl } else { 'not found yet' }))
    $rel = $null
    try { $rel = Get-Release $t } catch { Write-Host ('  (could not read the releases: ' + $_.Exception.Message + ')') }
    if ($rel) {
        $zip = [bool](Find-ReleaseAsset $rel "ExitLock-$t.zip")
        $sig = [bool](Find-ReleaseAsset $rel "ExitLock-$t.zip.sig")
        Write-Host ('  release: ' + $(if ($rel.draft) { 'draft' } else { 'PUBLISHED' }) + ', zip ' + $(if ($zip) { 'attached' } else { 'missing' }) +
                    ', signature ' + $(if ($sig) { 'attached' } else { 'missing' }) + '  ' + $rel.html_url)
    } else {
        Write-Host '  release: none yet (CI makes the draft)'
    }
    if ($rel -and -not $rel.draft) { return }
    Write-Host '  nothing is published.'
    Write-Host ''
    Write-Host 'Fix the cause above (a failed CI run: re-run its failed jobs on GitHub), then continue with:'
    Write-Host ("  powershell -NoProfile -ExecutionPolicy Bypass -File app\release.ps1 -Resume -Tag $t")
    Write-Host 'Or give this version up: delete the draft release on GitHub (if there is one), then'
    Write-Host ("  git push origin :refs/tags/$t ; git tag -d $t")
}

# ------------------------------------------------------------ the release

function Invoke-Release {
    # --- checks
    if (-not (Get-Command git -ErrorAction SilentlyContinue)) { throw 'git was not found' }
    if (-not (Get-Command gh -ErrorAction SilentlyContinue)) { throw 'the GitHub CLI (gh) was not found: https://cli.github.com/ (sign-release.ps1 uses it too)' }
    $r = Invoke-Native 'gh' @('auth', 'status')
    if ($r.Code -ne 0) { throw ('gh is not signed in (gh auth status): run gh auth login. ' + $r.Err) }
    Write-Step 'gh is signed in'

    $r = Invoke-Git @('remote', 'get-url', 'origin')
    $script:repo = Get-GitHubRepo $r.Out
    if ($r.Code -ne 0 -or -not $script:repo) { throw ('origin is not a GitHub repository: ' + $r.Out + $r.Err) }
    # gh (here and in sign-release.ps1) works on this repository, wherever it is run from
    $env:GH_REPO = $script:repo

    $version = Get-CsprojVersion ([IO.File]::ReadAllText($csproj))
    $want = 'v' + $version
    if ($Tag -and -not (Test-ReleaseTag $Tag)) { throw "the tag should look like v0.13.2: $Tag" }
    if (-not $Resume -and $Tag -and $Tag -ne $want) { throw "-Tag $Tag is not v<Version> from app\ExitLock.csproj ($want); bump the version there, or use -Resume to continue $Tag" }
    $t = $(if ($Tag) { $Tag } else { $want })
    $state.Tag = $t
    Write-Step ("$script:repo, version $version, tag $t" + $(if ($Resume) { ' (resume)' } else { '' }))

    $keyPath = $(if ($KeyFile) { $KeyFile } else { Join-Path $env:USERPROFILE '.exitlock\release-signing-key.xml' })
    if (-not (Test-Path -LiteralPath $keyPath)) { throw "no signing key at $keyPath (sign-release.ps1 -NewKey makes one; -KeyFile points to another)" }
    Write-Step "signing key: $keyPath"

    if ($Resume) {
        $r = Invoke-Git @('ls-remote', '--tags', 'origin', "refs/tags/$t")
        if ($r.Code -ne 0) { throw ('git ls-remote failed: ' + $r.Err) }
        if (-not $r.Out) { throw "tag $t is not on origin: nothing to resume (run without -Resume to release)" }
        $commit = Invoke-GhApi @("repos/$script:repo/commits/$t")
        $state.Sha = $commit.sha
        $state.Tagged = $true
        $rel = Get-Release $t
        if ($rel -and -not $rel.draft) {
            $state.Published = $true
            Write-Step ("$t is already published: " + $rel.html_url)
            return
        }
    } else {
        $r = Invoke-Git @('rev-parse', '--abbrev-ref', 'HEAD')
        if ($r.Out -ne 'main') { throw ('not on main (on ' + $r.Out + '): git switch main') }
        $r = Invoke-Git @('status', '--porcelain')
        if ($r.Code -ne 0) { throw ('git status failed: ' + $r.Err) }
        if ($r.Out) { throw ("the working tree has changes; commit or stash them first:`n" + $r.Out) }
        Write-Step 'fetching origin'
        $r = Invoke-Git @('fetch', '--quiet', 'origin')
        if ($r.Code -ne 0) { throw ('git fetch origin failed: ' + $r.Err) }
        $head = (Invoke-Git @('rev-parse', 'HEAD')).Out
        $remote = (Invoke-Git @('rev-parse', 'origin/main')).Out
        if ($head -ne $remote) {
            $c = (Invoke-Git @('rev-list', '--left-right', '--count', 'HEAD...origin/main')).Out -split '\s+'
            throw ('main is not the same as origin/main (' + $c[0] + ' commit(s) only here, ' + $c[1] + ' only on origin): git pull / git push first, and let CI run')
        }
        $state.Sha = $head
        Write-Step ('main is up to date with origin/main at ' + $head.Substring(0, 7))
        $r = Invoke-Git @('rev-parse', '-q', '--verify', "refs/tags/$t")
        if ($r.Code -eq 0) { throw "tag $t already exists here (git tag -d $t if it is left over; -Resume -Tag $t if it is pushed)" }
        $r = Invoke-Git @('ls-remote', '--tags', 'origin', "refs/tags/$t")
        if ($r.Code -ne 0) { throw ('git ls-remote failed: ' + $r.Err) }
        if ($r.Out) { throw "tag $t is already on origin: continue it with -Resume -Tag $t" }
        $rel = Get-Release $t
        if ($rel) { throw ("a release for $t already exists (" + $(if ($rel.draft) { 'draft' } else { 'published' }) + '): ' + $rel.html_url + ' ; delete it on GitHub first') }
        $latest = Invoke-GhApi @("repos/$script:repo/releases/latest") -AllowNotFound
        $latestTag = $(if ($latest) { $latest.tag_name } else { '' })
        if (-not (Test-NewerVersion $version $latestTag)) { throw "$want is not newer than the latest release ${latestTag}: bump <Version> in app\ExitLock.csproj" }
        Write-Step ('tag ' + $t + ' is free; latest release: ' + $(if ($latestTag) { $latestTag } else { 'none' }))
        $null = Wait-CiRun $head 'main' -NoWait:$DryRun
    }

    if ($DryRun) {
        Write-Host ''
        Write-Host 'Dry run: the checks passed. A release would now:'
        if (-not $Resume) { Write-Host ("  - git tag $t " + $state.Sha.Substring(0, 7) + "; git push origin $t") }
        Write-Host ("  - wait (every $PollSeconds s, at most $TimeoutMinutes min) for CI's run for $t and the draft release with ExitLock-$t.zip")
        Write-Host ("  - run app\sign-release.ps1 -Tag $t (key: $keyPath) and check that ExitLock-$t.zip.sig is on the draft")
        Write-Host ("  - " + $(if ($Yes) { 'publish' } else { 'ask "Publish ExitLock ' + $t + ' now? (y/N)", then publish' }) + ' the draft as the latest release')
        Write-Host 'Nothing was changed.'
        return
    }

    # --- tag
    if (-not $Resume) {
        $r = Invoke-Git @('tag', $t, $state.Sha)
        if ($r.Code -ne 0) { throw ("git tag $t failed: " + $r.Err) }
        Write-Step "pushing tag $t"
        $r = Invoke-Git @('push', 'origin', "refs/tags/$t")
        if ($r.Code -ne 0) {
            $null = Invoke-Git @('tag', '-d', $t)
            throw ("git push origin $t failed (the local tag was removed again; nothing changed on GitHub): " + $r.Err)
        }
        $state.Tagged = $true
        Write-Step "tag $t pushed"
    }

    # --- CI and the draft
    $run = Wait-CiRun $state.Sha $t -Track
    $rel = Wait-Draft $t
    if (-not $rel.draft) { $state.Published = $true; Write-Step ("$t is already published: " + $rel.html_url); return }

    # --- signature
    Write-Step "signing: app\sign-release.ps1 -Tag $t"
    $psExe = Join-Path $PSHOME 'powershell.exe'
    if (-not (Test-Path -LiteralPath $psExe)) { $psExe = Join-Path $PSHOME 'pwsh.exe' }
    $signArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $signer, '-Tag', $t)
    if ($KeyFile) { $signArgs += @('-KeyFile', $KeyFile) }
    $global:LASTEXITCODE = 0
    & $psExe @signArgs
    if ($LASTEXITCODE -ne 0) { throw ("app\sign-release.ps1 -Tag $t failed (exit code $LASTEXITCODE)") }
    $rel = Get-Release $t
    $zip = Find-ReleaseAsset $rel "ExitLock-$t.zip"
    $sig = Find-ReleaseAsset $rel "ExitLock-$t.zip.sig"
    if (-not $zip) { throw "ExitLock-$t.zip is no longer on the draft release" }
    if (-not $sig) { throw "sign-release.ps1 finished, but ExitLock-$t.zip.sig is not on the draft release" }
    Write-Step "signature attached: ExitLock-$t.zip.sig"

    # --- publish
    Write-Host ''
    Write-Host ("  ExitLock $t (commit " + $state.Sha.Substring(0, 7) + ')')
    foreach ($a in @($rel.assets)) {
        if ($a) { Write-Host ('    ' + $a.name.PadRight(32) + ' ' + (Format-Size $a.size) + '  (' + $a.state + ')') }
    }
    Write-Host ('  draft:  ' + $rel.html_url)
    Write-Host ('  CI run: ' + $run.html_url)
    Write-Host ''
    if (-not $Yes) {
        $answer = Read-Host "Publish ExitLock $t now? (y/N)"
        if ($answer -notmatch '^\s*(y|yes)\s*$') {
            Write-Host "Not published; $t stays a draft. Publish it later with:"
            Write-Host ("  powershell -NoProfile -ExecutionPolicy Bypass -File app\release.ps1 -Resume -Tag $t")
            Write-Host ('or press Publish on ' + $rel.html_url)
            return
        }
    }
    $pub = Invoke-GhApi @('-X', 'PATCH', "repos/$script:repo/releases/$($rel.id)", '-F', 'draft=false', '-f', 'make_latest=true')
    if ($null -eq $pub -or $pub.draft) { throw 'GitHub did not publish the release (it is still a draft)' }
    $state.Published = $true
    Write-Step ("published: ExitLock $t  " + $pub.html_url)
}

$oldEncoding = [Console]::OutputEncoding
$oldGhRepo = $env:GH_REPO
try {
    # gh writes UTF-8 (release notes in Chinese); read it as such
    try { [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false) } catch { }
    Invoke-Release
    $code = 0
} catch {
    Write-Host ''
    Write-Host ('FAILED: ' + $_.Exception.Message) -ForegroundColor Red
    if (-not $state.Published) { Write-State }
    $code = 1
} finally {
    try { [Console]::OutputEncoding = $oldEncoding } catch { }
    $env:GH_REPO = $oldGhRepo
}
exit $code
