<#
.SYNOPSIS
    Surgical patch of the TestController controller and/or web tier on a target node.

.DESCRIPTION
    Copies ONLY the files whose CONTENT actually differs between a freshly published payload
    and the target. Because it never mirrors, target-only state (WatchList.xml, Parameters\,
    Logs\, orchestrator.db, impact-*.db, maintenance-logs\) is untouched BY CONSTRUCTION
    rather than by remembering to exclude it.

    Files that exist on BOTH sides but must never be overwritten (appsettings.json, web.config,
    appsettings.Production.json) are listed in $ProtectedFiles and are never copied.

    DEFAULT RUN IS A DRY RUN. Nothing is copied until you pass -Apply.

    Safety behaviour:
      * Refuses to patch the controller while it is running (its assemblies are locked).
      * Backs up every file it is about to overwrite, and ABORTS if the backup count
        does not match the number of files it intends to copy.
      * Verifies every copied file by SHA256 after copying.
      * Web tier: drops app_offline.htm to release IIS in-process DLL locks, then removes it.
      * Reports any appsettings keys the build has but the target lacks (never edits the target
        config - the deployed one is hand-tuned and ahead of source).

.PARAMETER Component
    controller | web | both.  Default: both.

.PARAMETER Node
    Target machine. Default: JVGR22.

.PARAMETER Apply
    Actually copy. Without this the script only reports what it WOULD do.

.PARAMETER SkipBuild
    Reuse the existing staging payload instead of running dotnet publish again.

.PARAMETER IncludeSpa
    Also compare/deploy the React bundle into wwwroot. Off by default because the SPA
    usually has not changed; the script always TELLS you whether it differs.

.PARAMETER Rollback
    Restore a previous patch backup instead of deploying.

.PARAMETER BackupStamp
    Which backup to restore. Defaults to the most recent. Implies -Rollback.

.PARAMETER AllowPipelineFailures
    Deploy even when Validate All reports a blocked (FAIL) pipeline on the target. Without it, -Apply refuses.

.PARAMETER UnlockTimeoutSeconds
    How long to wait, after app_offline.htm, for every file about to be replaced to be released. If any is
    still locked when it expires, nothing is copied. Default 60.

.EXAMPLE
    # 1. See what would change (safe, read-only)
    .\deploy\Invoke-Patch.ps1

.EXAMPLE
    # 2. Do it for real, once the controller is closed on the target
    .\deploy\Invoke-Patch.ps1 -Apply

.EXAMPLE
    # 3. Web tier only, and push the SPA too
    .\deploy\Invoke-Patch.ps1 -Component web -IncludeSpa -Apply

.EXAMPLE
    # 4. Undo the last patch
    .\deploy\Invoke-Patch.ps1 -Rollback -Apply

.NOTES
    Close the controller from its TRAY ICON, not Task Manager: a force kill makes
    CrashDumpHelper write a very large dump file.
#>
[CmdletBinding()]
param(
    [ValidateSet('controller', 'web', 'both')]
    [string]$Component = 'both',
    [string]$Node = 'JVGR22',
    [switch]$Apply,
    [switch]$SkipBuild,
    [switch]$IncludeSpa,
    [switch]$Rollback,
    [string]$BackupStamp,
    [switch]$AllowDirty,
    [switch]$AllowPipelineFailures,
    [ValidateRange(1, 600)]
    [int]$UnlockTimeoutSeconds = 60,
    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
if ($BackupStamp) { $Rollback = $true }

$RepoRoot = Split-Path -Parent $PSScriptRoot
if (-not $RepoRoot) { $RepoRoot = (Get-Location).Path }
$Stage = Join-Path $env:TEMP 'tcpatch'

# Files present on BOTH sides that must never be overwritten. Everything else that is
# target-only is safe automatically because we only copy files that exist in the payload.
$ProtectedFiles = @{
    controller = @('appsettings.json')
    web        = @('appsettings.json', 'appsettings.Production.json', 'web.config')
}

$Targets = @{
    controller = @{
        Path    = "\\$Node\C`$\TestControllerService"
        Project = 'TestControllerGrpc\TestControllerGrpc.csproj'
        Stage   = Join-Path $Stage 'controller'
        Label   = 'WPF controller'
    }
    web = @{
        Path    = "\\$Node\C`$\inetpub\TestControllerWeb"
        Project = 'TestController.WebApi\TestController.WebApi.csproj'
        Stage   = Join-Path $Stage 'webapi'
        Label   = 'Web tier (IIS)'
    }
}

# ---------------------------------------------------------------- helpers

function Write-Step {
    param([string]$Text)
    Write-Host ''
    Write-Host ('=' * 78) -ForegroundColor DarkGray
    Write-Host "  $Text" -ForegroundColor Cyan
    Write-Host ('=' * 78) -ForegroundColor DarkGray
}

function Write-Ok   { param([string]$T) Write-Host "  [ OK ] $T" -ForegroundColor Green }
function Write-Warn { param([string]$T) Write-Host "  [WARN] $T" -ForegroundColor Yellow }
function Write-Bad  { param([string]$T) Write-Host "  [FAIL] $T" -ForegroundColor Red }
function Write-Info { param([string]$T) Write-Host "         $T" -ForegroundColor Gray }

function Get-Sha {
    param([string]$Path)
    return (Get-FileHash -Path $Path -Algorithm SHA256).Hash
}

function Test-ControllerRunning {
    param([string]$Machine)
    foreach ($port in 5100, 5200) {
        $probe = Test-NetConnection -ComputerName $Machine -Port $port -WarningAction SilentlyContinue
        if ($probe.TcpTestSucceeded) { return $true }
    }
    return $false
}

function Invoke-Publish {
    param([string]$Project, [string]$OutDir, [string]$Config)

    if (Test-Path $OutDir) { Remove-Item $OutDir -Recurse -Force }
    New-Item -ItemType Directory -Path $OutDir -Force | Out-Null

    $projPath = Join-Path $RepoRoot $Project
    Write-Info "publishing $Project ..."
    $log = & dotnet publish $projPath -c $Config -p:SkipSpaPublish=true -o $OutDir 2>&1 |
        ForEach-Object { $_.ToString() }

    $errors = @($log | Select-String -Pattern 'error CS|error MSB')
    if ($errors.Count -gt 0) {
        $errors | Select-Object -First 10 | ForEach-Object { Write-Bad $_.Line.Trim() }
        throw "Publish failed for $Project."
    }
    Write-Ok "published to $OutDir"
}

# Runs the NEW build's --validate-all against the target's live WatchList and Parameters. Returns the exit code.
function Invoke-ValidateAll {
    param([string]$Exe, [string]$TargetRoot, [string]$ReportPath)

    $watchList = Join-Path $TargetRoot 'WatchList.xml'
    $parameters = Join-Path $TargetRoot 'Parameters'
    if (-not (Test-Path $watchList)) { Write-Warn "Validate All: no WatchList at $watchList - skipped"; return 3 }

    $out = Join-Path $env:TEMP 'tcpatch-validate-all.txt'
    $argList = @('--validate-all', '--watchlist', "`"$watchList`"", '--report', "`"$ReportPath`"")
    if (Test-Path $parameters) { $argList += @('--parameters', "`"$parameters`"") }

    # A WinExe returns at once from '&'; Start-Process -Wait is what makes the exit code real.
    $p = Start-Process -FilePath $Exe -ArgumentList $argList -Wait -PassThru -NoNewWindow -RedirectStandardOutput $out
    Get-Content $out | Where-Object { $_ -match '^(Validate All|Note:|FAIL|WARN) ' } | ForEach-Object { Write-Info $_ }
    Write-Info "report: $ReportPath"
    return $p.ExitCode
}

# Returns the minimal set of relative paths whose content differs.
function Get-ChangedFile {
    param(
        [string]$SourceRoot,
        [string]$TargetRoot,
        [string[]]$Protected,
        [switch]$SkipWwwroot
    )

    $protectedSet = @{}
    foreach ($p in $Protected) { $protectedSet[$p.ToLowerInvariant()] = $true }

    $changed = New-Object System.Collections.Generic.List[object]
    $srcLen = $SourceRoot.Length + 1

    foreach ($file in Get-ChildItem -Path $SourceRoot -Recurse -File) {
        $rel = $file.FullName.Substring($srcLen)

        if ($protectedSet.ContainsKey($rel.ToLowerInvariant())) { continue }
        if ($SkipWwwroot -and $rel -like 'wwwroot\*') { continue }

        $dst = Join-Path $TargetRoot $rel
        if (-not (Test-Path $dst)) {
            $changed.Add([pscustomobject]@{ Rel = $rel; Reason = 'new'; Old = 0; New = $file.Length })
            continue
        }

        $dstItem = Get-Item $dst
        if ((Get-Sha $file.FullName) -eq (Get-Sha $dst)) { continue }

        # A .NET assembly gets a fresh MVID on every compile, so an unchanged source file still
        # produces a new hash. Identical size means "recompiled", not "behaviour changed".
        $reason = 'changed'
        if ($dstItem.Length -eq $file.Length) { $reason = 'rebuilt' }

        $changed.Add([pscustomobject]@{
            Rel = $rel; Reason = $reason; Old = $dstItem.Length; New = $file.Length
        })
    }
    return $changed
}

function Backup-File {
    param([string]$TargetRoot, $Changed, [string]$Stamp)

    $backupRoot = Join-Path $TargetRoot "_patchbackup\$Stamp"
    New-Item -ItemType Directory -Path $backupRoot -Force | Out-Null

    $expected = @($Changed | Where-Object { $_.Reason -ne 'new' }).Count
    $done = 0
    foreach ($item in $Changed) {
        $dst = Join-Path $TargetRoot $item.Rel
        if (-not (Test-Path $dst)) { continue }   # 'new' files have nothing to back up
        $bak = Join-Path $backupRoot $item.Rel
        New-Item -ItemType Directory -Path (Split-Path $bak -Parent) -Force | Out-Null
        Copy-Item -Path $dst -Destination $bak -Force
        $done++
    }

    # A backup that silently copies nothing is how a rollback point gets destroyed.
    if ($done -ne $expected) {
        throw "ABORT: backed up $done file(s) but expected $expected. Nothing has been overwritten."
    }

    Write-Ok "backed up $done file(s) to _patchbackup\$Stamp"
    return $backupRoot
}

# Where the controller keeps run-history.db on the target, as a UNC path. Mirrors RunHistoryLocation.Resolve:
# RunHistory:DatabasePath (relative = under the Data folder), else C:\TestControllerService\Data\run-history.db.
function Get-ControllerDataFile {
    param([string]$TargetRoot, [string]$Node)

    $dir = 'C:\TestControllerService\Data'
    $file = 'run-history.db'
    $cfgPath = Join-Path $TargetRoot 'appsettings.json'
    if (Test-Path $cfgPath) {
        $cfg = Get-Content $cfgPath -Raw | ConvertFrom-Json
        if ($cfg.RunHistory -and $cfg.RunHistory.DatabasePath) { $file = $cfg.RunHistory.DatabasePath }
    }
    # [IO.Path]::Combine, not Join-Path: the drive is the target node's and may not exist here.
    $local = [IO.Path]::Combine($dir, $file)
    if ($local -match '^([A-Za-z]):\\(.*)$') { return "\\$Node\$($Matches[1])`$\$($Matches[2])" }
    return $local
}

# Copies run-history.db into _patchbackup\data-<stamp>. Kept out of <stamp> so a rollback never rewinds the history.
function Backup-DataFile {
    param([string]$TargetRoot, [string]$DataFile, [string]$Stamp)

    if (-not (Test-Path $DataFile)) { Write-Info "no $(Split-Path $DataFile -Leaf) yet - nothing to back up"; return $null }

    $dest = Join-Path $TargetRoot "_patchbackup\data-$Stamp"
    New-Item -ItemType Directory -Path $dest -Force | Out-Null
    $copy = Join-Path $dest (Split-Path $DataFile -Leaf)
    Copy-Item -Path $DataFile -Destination $copy -Force
    if ((Get-Sha $DataFile) -ne (Get-Sha $copy)) {
        throw "ABORT: backup of $DataFile does not match the original. Nothing has been overwritten."
    }
    Write-Ok "backed up $(Split-Path $DataFile -Leaf) to _patchbackup\data-$Stamp"
    return $copy
}

function Copy-Verified {
    param([string]$SourceRoot, [string]$TargetRoot, $Changed)

    $failed = New-Object System.Collections.Generic.List[string]
    foreach ($item in $Changed) {
        $src = Join-Path $SourceRoot $item.Rel
        $dst = Join-Path $TargetRoot $item.Rel
        $dstDir = Split-Path $dst -Parent
        if (-not (Test-Path $dstDir)) { New-Item -ItemType Directory -Path $dstDir -Force | Out-Null }

        $copied = $false
        for ($try = 1; $try -le 12 -and -not $copied; $try++) {
            try {
                Copy-Item -Path $src -Destination $dst -Force -ErrorAction Stop
                $copied = $true
            }
            catch {
                Start-Sleep -Milliseconds 500   # IIS/controller may still be releasing the lock
            }
        }
        if (-not $copied) { $failed.Add("$($item.Rel) (locked)"); continue }

        if ((Get-Sha $src) -ne (Get-Sha $dst)) { $failed.Add("$($item.Rel) (hash mismatch)") }
    }
    return $failed
}

# Flattens JSON to path=value leaves so a config comparison is provable, not eyeballed.
function Get-JsonLeaf {
    param($Node, [string]$Prefix)

    $out = New-Object System.Collections.Generic.List[string]
    if ($Node -is [System.Management.Automation.PSCustomObject]) {
        foreach ($prop in $Node.PSObject.Properties) {
            $out.AddRange([string[]]@(Get-JsonLeaf -Node $prop.Value -Prefix "$Prefix/$($prop.Name)"))
        }
    }
    elseif ($Node -is [Object[]]) {
        for ($i = 0; $i -lt $Node.Count; $i++) {
            $out.AddRange([string[]]@(Get-JsonLeaf -Node $Node[$i] -Prefix "$Prefix[$i]"))
        }
    }
    else {
        $out.Add("$Prefix=$Node")
    }
    return $out.ToArray()
}

function Compare-Config {
    param([string]$PublishedPath, [string]$DeployedPath)

    if (-not (Test-Path $PublishedPath) -or -not (Test-Path $DeployedPath)) { return }

    $published = Get-Content $PublishedPath -Raw | ConvertFrom-Json
    $deployed = Get-Content $DeployedPath -Raw | ConvertFrom-Json

    $pubLeaves = @(Get-JsonLeaf -Node $published -Prefix '' | Where-Object { $_ -notmatch '(^|/)//' })
    $depKeys = @(Get-JsonLeaf -Node $deployed -Prefix '' | ForEach-Object { ($_ -split '=', 2)[0] })
    $missing = @($pubLeaves | Where-Object { $depKeys -notcontains ($_ -split '=', 2)[0] })

    if ($missing.Count -eq 0) {
        Write-Ok 'appsettings: target has every key present in the published config'
        return
    }

    # Reported, never auto-applied: the deployed config is hand-tuned and ahead of source,
    # so a generic rewrite risks reformatting or dropping operator values.
    Write-Warn "appsettings: $($missing.Count) real key(s) exist in the build but NOT on the target:"
    foreach ($leaf in $missing) {
        $parts = $leaf -split '=', 2
        $value = $parts[1]
        if ($parts[0] -match 'password|secret|token|apikey|api_key|\bpat\b|credential') { $value = '***masked***' }
        Write-Info "  $($parts[0]) = $value"
    }
    Write-Info 'Add these by hand to the target appsettings.json, then re-run to confirm.'
}

function Compare-AgentRoster {
    param([string]$ControllerConfig, [string]$WebConfig)

    if (-not (Test-Path $ControllerConfig) -or -not (Test-Path $WebConfig)) { return }

    try {
        $ctl = @((Get-Content $ControllerConfig -Raw | ConvertFrom-Json).Agents | ForEach-Object { $_.Name })
        $web = @((Get-Content $WebConfig -Raw | ConvertFrom-Json).Agents | ForEach-Object { $_.Name })
    }
    catch {
        Write-Warn "agents: could not compare rosters - $($_.Exception.Message)"
        return
    }

    $onlyCtl = @($ctl | Where-Object { $web -notcontains $_ })
    $onlyWeb = @($web | Where-Object { $ctl -notcontains $_ })

    if ($onlyCtl.Count -eq 0 -and $onlyWeb.Count -eq 0) {
        Write-Ok "agents: controller and web rosters match ($($ctl.Count) agent(s))"
        return
    }

    # An agent missing from a host's Agents[] does not exist to that host - there is no enable flag.
    Write-Warn 'agents: controller and web rosters DIFFER - a host cannot see an agent it does not list.'
    if ($onlyCtl.Count -gt 0) { Write-Info "  controller only : $($onlyCtl -join ', ')" }
    if ($onlyWeb.Count -gt 0) { Write-Info "  web only        : $($onlyWeb -join ', ')" }}

function Invoke-PatchRollback {
    param([string]$TargetRoot, [string]$Stamp, [string]$Label, [switch]$DoIt, [switch]$TakeOffline, [int]$TimeoutSeconds = 60)

    $root = Join-Path $TargetRoot '_patchbackup'
    if (-not (Test-Path $root)) { Write-Warn "$Label - no backups found"; return $true }

    if (-not $Stamp) {
        # Only deploy stamps: data-<stamp> folders hold history, not files to put back.
        $latest = Get-ChildItem $root -Directory | Where-Object { $_.Name -match '^\d{8}-\d{6}$' } |
            Sort-Object Name -Descending | Select-Object -First 1
        if (-not $latest) { Write-Warn "$Label - no backups found"; return $true }
        $Stamp = $latest.Name
    }

    $from = Join-Path $root $Stamp
    if (-not (Test-Path $from)) { Write-Bad "$Label - backup '$Stamp' not found"; return $false }

    $files = @(Get-ChildItem $from -Recurse -File)
    Write-Info "$Label - restoring $($files.Count) file(s) from $Stamp"
    if (-not $DoIt) { $files | ForEach-Object { Write-Info "  would restore $($_.Name)" }; return $true }

    $len = $from.Length + 1
    $targets = @($files | ForEach-Object { Join-Path $TargetRoot $_.FullName.Substring($len) })

    $offline = $null
    if ($TakeOffline) {
        $offline = Join-Path $TargetRoot 'app_offline.htm'
        Set-Content -Path $offline -Value '<html><body><h2>Updating - back shortly</h2></body></html>' -Encoding ASCII
        Write-Info 'app_offline.htm placed (releases IIS in-process DLL locks)'
    }
    try {
        $locked = @(Wait-FileUnlocked -Paths $targets -TimeoutSeconds $TimeoutSeconds)
        if ($locked.Count -gt 0) {
            Write-Bad "$Label - $($locked.Count) file(s) still locked after $TimeoutSeconds s; nothing restored:"
            $locked | ForEach-Object { Write-Bad "  $_" }
            return $false
        }

        $bad = New-Object System.Collections.Generic.List[string]
        foreach ($file in $files) {
            $dst = Join-Path $TargetRoot $file.FullName.Substring($len)
            Copy-Item -Path $file.FullName -Destination $dst -Force
            if ((Get-Sha $file.FullName) -ne (Get-Sha $dst)) { $bad.Add($file.FullName.Substring($len)) }
        }
        if ($bad.Count -gt 0) {
            Write-Bad "$Label - $($bad.Count) restored file(s) do not match the backup:"
            $bad | ForEach-Object { Write-Bad "  $_" }
            return $false
        }
    }
    finally {
        if ($offline -and (Test-Path $offline)) { Remove-Item $offline -Force; Write-Info 'app_offline.htm removed' }
    }

    Write-Ok "$Label - restored and SHA256-verified $($files.Count) file(s)"

    # The deploy being undone recorded itself; leaving that record would mislead the next dry run.
    $marker = Join-Path $root 'DEPLOYED_COMMIT.txt'
    if ((Test-Path $marker) -and ((Get-Content $marker) -match "^$([regex]::Escape($Stamp))")) {
        Rename-Item $marker "DEPLOYED_COMMIT.rolledback-$Stamp.txt"
        Write-Info "deploy record for $Stamp marked rolled back"
    }
    return $true
}

# The web tier ships the COMMITTED bundle in TestController.WebApi\wwwroot (publish runs with SkipSpaPublish), so a
# source commit after the last bundle commit means the target would get yesterday's UI. Returns why, or $null.
function Get-StaleSpaReason {
    param([string]$RepoRoot)

    $srcPaths = @('TestController.WebClient/src', 'TestController.WebClient/index.html', 'TestController.WebClient/package.json',
                  'TestController.WebClient/vite.config.ts', 'TestController.WebClient/tailwind.config.js')
    $src = (& git -C $RepoRoot rev-list -1 HEAD -- @srcPaths 2>$null | Out-String).Trim()
    $bundle = (& git -C $RepoRoot rev-list -1 HEAD -- 'TestController.WebApi/wwwroot' 2>$null | Out-String).Trim()
    if (-not $src -or $src -eq $bundle) { return $null }
    if ($bundle) {
        $null = & git -C $RepoRoot merge-base --is-ancestor $src $bundle 2>$null
        if ($LASTEXITCODE -eq 0) { return $null }
    }

    $what = (& git -C $RepoRoot log -1 --pretty='%h %s' $src | Out-String).Trim()
    $built = if ($bundle) { (& git -C $RepoRoot log -1 --pretty='%h' $bundle | Out-String).Trim() } else { 'never' }
    return "web client source changed in $what after the bundle was last committed ($built)"
}

# Paths (of those that exist) that cannot be opened exclusively; waits until all are free or the timeout passes.
function Wait-FileUnlocked {
    param([string[]]$Paths, [int]$TimeoutSeconds = 60)

    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ($true) {
        $locked = @(foreach ($p in $Paths) {
            if (-not (Test-Path -LiteralPath $p)) { continue }
            try { [IO.File]::Open($p, 'Open', 'ReadWrite', 'None').Dispose() }
            catch { $p }
        })
        if ($locked.Count -eq 0 -or (Get-Date) -ge $deadline) { return $locked }
        Start-Sleep -Milliseconds 500
    }
}

# ---------------------------------------------------------------- main

$components = @()
if ($Component -eq 'both') { $components = @('controller', 'web') } else { $components = @($Component) }

Write-Step "TestController surgical patch  ->  $Node"
Write-Info "component(s) : $($components -join ', ')"
Write-Info "mode         : $(if ($Apply) { 'APPLY (files will be written)' } else { 'DRY RUN (nothing will be written)' })"
Write-Info "configuration: $Configuration"

# ---- rollback path -------------------------------------------------------
if ($Rollback) {
    Write-Step 'ROLLBACK'
    $rollbackOk = $true
    foreach ($name in $components) {
        if (-not (Invoke-PatchRollback -TargetRoot $Targets[$name].Path -Stamp $BackupStamp `
                                       -Label $Targets[$name].Label -DoIt:$Apply `
                                       -TakeOffline:($name -eq 'web') -TimeoutSeconds $UnlockTimeoutSeconds)) {
            $rollbackOk = $false
        }
    }
    if (-not $Apply) { Write-Warn 'DRY RUN - re-run with -Apply to actually restore.' }
    if (-not $rollbackOk) { Write-Bad 'Rollback did NOT complete - see above.'; exit 1 }
    return
}

# ---- reachability --------------------------------------------------------
Write-Step 'PRECHECK'
foreach ($name in $components) {
    if (Test-Path $Targets[$name].Path) { Write-Ok "$($Targets[$name].Label) share reachable" }
    else { throw "Cannot reach $($Targets[$name].Path). Check the share and your permissions." }
}

$controllerUp = Test-ControllerRunning -Machine $Node
if ($components -contains 'controller') {
    if ($controllerUp) {
        Write-Bad "Controller is RUNNING on $Node (port 5100/5200 open) - its assemblies are locked."
        Write-Info 'Close it from the TRAY ICON on the target (not Task Manager), then re-run.'
        if ($Apply) { throw 'Refusing to patch a running controller.' }
    }
    else { Write-Ok 'Controller is stopped - safe to patch' }
}

# ---- source provenance ---------------------------------------------------
# A stamp has to be reproducible from git, and the payload is the whole working TREE, not the
# change you happen to be thinking about - so say exactly what is going out.
Write-Step 'SOURCE'

$gitOk = $false
try {
    $null = & git -C $RepoRoot rev-parse --is-inside-work-tree 2>$null
    $gitOk = ($LASTEXITCODE -eq 0)
}
catch { $gitOk = $false }

if (-not $gitOk) {
    Write-Warn 'Not a git working tree - provenance cannot be verified.'
    if (-not $AllowDirty) { throw 'Refusing to deploy from a non-git source. Pass -AllowDirty to override.' }
}
else {
    $branch  = (& git -C $RepoRoot rev-parse --abbrev-ref HEAD).Trim()
    $head    = (& git -C $RepoRoot rev-parse --short HEAD).Trim()
    $subject = (& git -C $RepoRoot log -1 --pretty=%s).Trim()
    Write-Info "branch       : $branch"
    Write-Info "commit       : $head  $subject"

    $dirty = @(& git -C $RepoRoot status --porcelain)
    if ($dirty.Count -gt 0) {
        Write-Bad "Working tree has $($dirty.Count) uncommitted change(s):"
        $dirty | Select-Object -First 25 | ForEach-Object { Write-Info "   $_" }
        if ($dirty.Count -gt 25) { Write-Info "   ... and $($dirty.Count - 25) more" }

        if (-not $AllowDirty) {
            throw 'Refusing to deploy from a dirty working tree. Commit first, or pass -AllowDirty.'
        }
        Write-Warn '-AllowDirty: shipping UNCOMMITTED work. This stamp is NOT reproducible from git.'
    }
    else { Write-Ok 'Working tree is clean' }

    if ($components -contains 'web') {
        $stale = Get-StaleSpaReason -RepoRoot $RepoRoot
        if (-not $stale) { Write-Ok 'SPA bundle in TestController.WebApi\wwwroot is current with the web client source' }
        elseif ($IncludeSpa) {
            Write-Bad "SPA bundle is stale: $stale"
            Write-Info 'Fix: cd TestController.WebClient; npm run build; copy dist\* over TestController.WebApi\wwwroot; commit both.'
            throw 'Refusing to ship a stale SPA bundle.'
        }
        else { Write-Warn "SPA bundle is stale ($stale); without -IncludeSpa the target keeps its current web client." }
    }

    foreach ($name in $components) {
        $marker = Join-Path $Targets[$name].Path '_patchbackup\DEPLOYED_COMMIT.txt'
        if (-not (Test-Path $marker)) {
            Write-Info "$($Targets[$name].Label): no previous deploy recorded - cannot diff"
            continue
        }

        $prev = ((Get-Content $marker -Raw) -split "`n")[0].Trim()
        $null = & git -C $RepoRoot cat-file -e "$prev^{commit}" 2>$null
        if ($LASTEXITCODE -ne 0) {
            Write-Warn "$($Targets[$name].Label): recorded commit $prev is not in this repo - cannot diff"
            continue
        }

        $commits = @(& git -C $RepoRoot log --oneline "$prev..HEAD" 2>$null)
        $files   = @(& git -C $RepoRoot diff --name-only "$prev..HEAD" 2>$null)

        Write-Info "$($Targets[$name].Label): $($commits.Count) commit(s) / $($files.Count) file(s) since $prev"
        $commits | Select-Object -First 20 | ForEach-Object { Write-Info "   $_" }
        if ($commits.Count -gt 20) { Write-Info "   ... and $($commits.Count - 20) more" }
        $files | Select-Object -First 30 | ForEach-Object { Write-Info "   ~ $_" }
        if ($files.Count -gt 30) { Write-Info "   ~ ... and $($files.Count - 30) more" }
    }
}

# ---- build ---------------------------------------------------------------
Write-Step 'BUILD'
foreach ($name in $components) {
    if ($SkipBuild -and (Test-Path $Targets[$name].Stage)) {
        Write-Warn "$($Targets[$name].Label) - reusing existing payload (-SkipBuild)"
        continue
    }
    Invoke-Publish -Project $Targets[$name].Project -OutDir $Targets[$name].Stage -Config $Configuration
}

# ---- validate all --------------------------------------------------------
# The payload never carries WatchList.xml or Parameters\, so the question is whether the NEW build accepts
# the target's live files. Exit 2 (a blocked pipeline) stops -Apply unless -AllowPipelineFailures.
$validationBlocked = $false
if ($components -contains 'controller') {
    Write-Step 'VALIDATE ALL'
    $exe = Join-Path $Targets.controller.Stage 'TestControllerGrpc.exe'
    $report = Join-Path $Stage 'validate-all.md'
    $code = Invoke-ValidateAll -Exe $exe -TargetRoot $Targets.controller.Path -ReportPath $report
    switch ($code) {
        0 { Write-Ok 'Validate All: every pipeline is ready' }
        1 { Write-Warn 'Validate All: warnings only - deploy allowed' }
        2 {
            if ($AllowPipelineFailures) {
                Write-Warn 'Validate All: blocked pipeline(s) - deploying anyway (-AllowPipelineFailures)'
            }
            else {
                $validationBlocked = $true
                Write-Bad 'Validate All: blocked pipeline(s) on the target - fix them, or pass -AllowPipelineFailures'
                if ($Apply) { throw 'Refusing to deploy: Validate All reported a blocked pipeline (exit code 2).' }
            }
        }
        default { Write-Warn "Validate All: could not validate (exit code $code) - see the output above" }
    }
}

# ---- compare + patch -----------------------------------------------------
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$anyFailure = $false
$patchedTargets = New-Object System.Collections.Generic.List[string]

foreach ($name in $components) {
    $spec = $Targets[$name]
    Write-Step "$($spec.Label)  ->  $($spec.Path)"

    $skipWww = -not $IncludeSpa
    $changed = @(Get-ChangedFile -SourceRoot $spec.Stage -TargetRoot $spec.Path `
                                 -Protected $ProtectedFiles[$name] -SkipWwwroot:$skipWww)

    Write-Info "protected (never copied): $($ProtectedFiles[$name] -join ', ')"
    if ($name -eq 'web' -and -not $IncludeSpa) { Write-Info 'wwwroot skipped (pass -IncludeSpa to include the SPA)' }

    if ($changed.Count -eq 0) {
        Write-Ok 'Nothing to patch - target already matches this build.'
    }
    else {
        $real = @($changed | Where-Object { $_.Reason -ne 'rebuilt' })
        $rebuilt = @($changed | Where-Object { $_.Reason -eq 'rebuilt' })

        Write-Host ''
        if ($real.Count -gt 0) {
            Write-Host "  $($real.Count) file(s) with REAL content changes:" -ForegroundColor White
            foreach ($item in ($real | Sort-Object Rel)) {
                if ($item.Reason -eq 'new') { $delta = "NEW, $($item.New) bytes" }
                else { $delta = "$($item.Old) -> $($item.New) bytes" }
                Write-Host ("    {0,-52} {1}" -f $item.Rel, $delta) -ForegroundColor White
            }
        }
        else {
            Write-Ok 'No real content changes detected (no file changed size).'
        }

        if ($rebuilt.Count -gt 0) {
            Write-Info "$($rebuilt.Count) file(s) same size but new hash - recompiled only (MVID churn)."
            Write-Info 'These are copied too, so the target keeps one coherent build set.'
        }
    }

    # appsettings drift is reported for every run, apply or not
    Compare-Config -PublishedPath (Join-Path $spec.Stage 'appsettings.json') `
                   -DeployedPath (Join-Path $spec.Path 'appsettings.json')

    if ($name -eq 'web') {
        Compare-AgentRoster -ControllerConfig (Join-Path $Targets.controller.Path 'appsettings.json') `
                            -WebConfig (Join-Path $spec.Path 'appsettings.Production.json')
    }

    if ($changed.Count -eq 0) { continue }
    if (-not $Apply) { Write-Warn 'DRY RUN - nothing copied.'; continue }

    Backup-File -TargetRoot $spec.Path -Changed $changed -Stamp $stamp | Out-Null
    if ($name -eq 'controller') {
        Backup-DataFile -TargetRoot $spec.Path -DataFile (Get-ControllerDataFile -TargetRoot $spec.Path -Node $Node) -Stamp $stamp | Out-Null
    }

    $offline = $null
    if ($name -eq 'web') {
        $offline = Join-Path $spec.Path 'app_offline.htm'
        Set-Content -Path $offline -Value '<html><body><h2>Updating - back shortly</h2></body></html>' -Encoding ASCII
        Write-Info 'app_offline.htm placed (releases IIS in-process DLL locks)'
    }

    try {
        # Copying into a still-loaded file fails mid-set and leaves a half-patched target; wait for all, or copy none.
        $locked = @(Wait-FileUnlocked -Paths @($changed | ForEach-Object { Join-Path $spec.Path $_.Rel }) `
                                      -TimeoutSeconds $UnlockTimeoutSeconds)
        if ($locked.Count -gt 0) {
            $failed = @($locked | ForEach-Object { "$($_.Substring($spec.Path.Length + 1)) (still locked after $UnlockTimeoutSeconds s - nothing copied)" })
        }
        else {
            $failed = @(Copy-Verified -SourceRoot $spec.Stage -TargetRoot $spec.Path -Changed $changed)
        }
    }
    finally {
        if ($offline -and (Test-Path $offline)) {
            Remove-Item $offline -Force
            Write-Info 'app_offline.htm removed'
        }
    }

    if ($failed.Count -eq 0) {
        Write-Ok "patched and SHA256-verified $($changed.Count) file(s)"
        $patchedTargets.Add($spec.Path)
    }
    else {
        $anyFailure = $true
        Write-Bad "$($failed.Count) file(s) failed:"
        $failed | ForEach-Object { Write-Bad "  $_" }
        Write-Info "Roll back with: .\deploy\Invoke-Patch.ps1 -Component $Component -Rollback -BackupStamp $stamp -Apply"
    }
}

# ---- verify --------------------------------------------------------------
if ($Apply -and $components -contains 'web') {
    Write-Step 'WEB HEALTH'
    foreach ($url in "http://$Node`:81/healthz/live", "http://$Node`:81/healthz/ready") {
        try {
            $resp = Invoke-WebRequest -Uri $url -UseBasicParsing -TimeoutSec 30
            Write-Ok "$url -> $($resp.StatusCode)"
        }
        catch {
            $anyFailure = $true
            Write-Bad "$url -> $($_.Exception.Message)"
        }
    }
}

# ---- record --------------------------------------------------------------
# Only a deploy that fully succeeded may claim a commit; a partial one would mislead the next dry run.
if ($Apply -and $gitOk -and $patchedTargets.Count -gt 0) {
    if ($anyFailure) {
        Write-Warn 'deploy record NOT written: the patch did not fully succeed.'
    }
    else {
        $headFull = (& git -C $RepoRoot rev-parse HEAD).Trim()
        $note = if ($AllowDirty -and $dirty.Count -gt 0) { "  (DIRTY: $($dirty.Count) uncommitted file(s))" } else { '' }
        foreach ($target in $patchedTargets) {
            Set-Content -Path (Join-Path $target '_patchbackup\DEPLOYED_COMMIT.txt') -Value "$headFull`n$stamp$note" -Encoding ASCII
        }
        Write-Info "recorded deployed commit $($headFull.Substring(0,8))$note on $($patchedTargets.Count) target(s)"
    }
}

Write-Step 'SUMMARY'
if (-not $Apply) {
    Write-Warn 'DRY RUN complete. Re-run with -Apply to write the changes.'
    if ($validationBlocked) {
        Write-Bad '-Apply will REFUSE: Validate All found a blocked pipeline (see VALIDATE ALL above).'
        exit 2
    }
}
elseif ($anyFailure) {
    Write-Bad "Patch completed WITH FAILURES. Rollback stamp: $stamp"
    exit 1
}
else {
    Write-Ok "Patch complete. Rollback stamp: $stamp"
    if ($components -contains 'controller') {
        Write-Warn 'The controller is a desktop app with no scheduled task - START IT MANUALLY on the target.'
    }
}
