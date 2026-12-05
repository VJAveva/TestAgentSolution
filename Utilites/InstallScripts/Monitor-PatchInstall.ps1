<#
.SYNOPSIS
    Runs (optionally) and monitors an AVEVA System Platform PATCH install,
    printing one merged timeline from three sources.

.DESCRIPTION
    Sources (all followed live, only files/events from this run):
      [PM ] PatchManagerDeveloper*.log  - phases, each patch start/finish with
                                          return code, reboot flags, post-install
                                          steps (aahPatchUtility, GalaxyPatcher...)
      [PM ] PatchManager*.log           - Patch Manager start/exit
      [MSI] MSIandMSP*.log (UTF-16)     - per-product Windows Installer result
                                          and restart requests
      [EVT] Event Viewer, Application,  - MsiInstaller events (failures, and
            provider MsiInstaller          anything the MSI log did not show)

    Logs are searched under
      <Common Files>\ArchestrA\Install\WWPatches\<product>\   (64-bit and x86)
      %TEMP%\WWPatches and C:\Users\*\AppData\Local\Temp\...\WWPatches
    Lines from all sources are sorted by time before printing, so the console
    reads as one timeline. Everything is also written to the monitor log.

    At the end the patch logs are copied to <LogDir>\PatchLogs_<timestamp>\
    so TestAgent can collect them.

.PARAMETER SetupExe
    Patch exe to run (e.g. ...\System Platform\SP2023R2SP2_Patch01.exe).
    Leave out to only monitor a patch install started some other way.

.PARAMETER ResponseFile
    Optional response file passed to /silentnoreboot.

.OUTPUTS
    <LogDir>\PatchResult_<time>.json  - everything the run found
    <LogDir>\PatchReport_<time>.html  - email-ready report (New-InstallReport.ps1)
    <LogDir>\PatchReport_Latest.html  - copy of the newest report

.EXIT CODES
    0    = all patches installed
    3010 = all patches installed, reboot required
    1    = one or more patches / steps failed
    2    = timed out
    3    = nothing was installed (no applicable patches, or nothing ran)

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File Monitor-PatchInstall.ps1 `
        -SetupExe "\\server\drop\P01\Deliverables\System Platform\SP2023R2SP2_Patch01.exe"

.EXAMPLE
    # monitor only (patch started elsewhere)
    powershell -NoProfile -ExecutionPolicy Bypass -File Monitor-PatchInstall.ps1 -TimeoutMinutes 60
#>
param(
    [string]$SetupExe,
    [string]$ResponseFile,
    [string]$PatchLogRoot,
    [string]$LogDir = 'C:\InstallLogs',
    [int]$PollSeconds = 10,
    [int]$TimeoutMinutes = 90,
    [int]$StallMinutes = 15,  # stop when no log grows and no patch finishes for this long
    [string]$KnownMessagesFile,
    [string]$ResultFile,      # result JSON for the HTML report (default <LogDir>\PatchResult_<time>.json)
    [string]$BatchLog         # batch log path, listed in the report
)

$ErrorActionPreference = 'Continue'
$startTime = Get-Date
$since     = $startTime.AddMinutes(-2)      # ignore logs from earlier runs
$deadline  = $startTime.AddMinutes($TimeoutMinutes)
$stamp     = $startTime.ToString('yyyyMMdd_HHmmss')

New-Item -ItemType Directory -Force -Path $LogDir -ErrorAction SilentlyContinue | Out-Null
$monitorLog = Join-Path $LogDir "PatchMonitor_$stamp.log"

# ------------------------------------------------------------------
# State
# ------------------------------------------------------------------
$script:seq        = 0
$script:pending    = New-Object System.Collections.Generic.List[object]
$script:planned    = New-Object System.Collections.Generic.List[string]
$script:notApplic  = New-Object System.Collections.Generic.List[string]
$script:patchList  = New-Object System.Collections.Generic.List[object]   # one entry per patch file
$script:rebootBy   = New-Object System.Collections.Generic.List[string]
$script:failures   = New-Object System.Collections.Generic.List[string]
$script:stepList   = New-Object System.Collections.Generic.List[object]
$script:warnList   = New-Object System.Collections.Generic.List[object]
$script:failLines  = New-Object System.Collections.Generic.List[string]
$script:missing    = New-Object System.Collections.Generic.List[string]
$script:product    = ''
$script:evtErrors  = 0
$script:evtReadable = $false
$script:msiResults = [ordered]@{}   # product -> status
$script:seenEvents = New-Object 'System.Collections.Generic.HashSet[long]'
$script:curFile    = $null
$script:curStart   = $null
$script:curProg    = $null
$script:curProgRc  = $null
$script:pmExited   = $false
$script:noApplic   = $false
$script:activity   = $false
$script:lastMsiT   = $null
$script:readers    = @{
    Dev  = @{ Path = $null; Pos = 0; Rem = ''; Enc = [Text.Encoding]::UTF8 }
    Main = @{ Path = $null; Pos = 0; Rem = ''; Enc = [Text.Encoding]::UTF8 }
    Msi  = @{ Path = $null; Pos = 0; Rem = ''; Enc = [Text.Encoding]::Unicode }
}
$okCodes = @(0, 3010, 1641)

# Error codes in plain words
$codeText = @{
    '0' = 'success'; '3010' = 'success, restart needed'; '1641' = 'success, restart started'
    '1602' = 'cancelled'; '1603' = 'fatal install error'; '1605' = 'product not installed'
    '1612' = 'install source not available'; '1618' = 'another install is running'
    '1619' = 'package not found / could not be opened'; '1620' = 'package could not be opened'
    '1625' = 'blocked by system policy'; '1638' = 'another version is already installed'
    '1639' = 'invalid command line'; '1' = 'failed'
}
function Explain([string]$Code) {
    $c = "$Code".Trim()
    if ($codeText.ContainsKey($c)) { return "$c ($($codeText[$c]))" }
    if ($c) { return "code $c (see MSI log)" }
    return $c
}

# Known harmless messages: shown as [NOTE] with a note, never as FAIL.
# Read from KnownInstallMessages.txt next to this script (regex | note);
# the two Patch Manager messages below are the fallback.
if (-not $KnownMessagesFile) { $KnownMessagesFile = Join-Path $PSScriptRoot 'KnownInstallMessages.txt' }
$knownHarmless = New-Object System.Collections.Generic.List[object]
if (Test-Path -LiteralPath $KnownMessagesFile) {
    foreach ($kl in (Get-Content -LiteralPath $KnownMessagesFile -ErrorAction SilentlyContinue)) {
        $kt = "$kl".Trim()
        if (-not $kt -or $kt.StartsWith('#')) { continue }
        $kp = $kt -split '\s*\|\s*', 2
        try { [void][regex]::new($kp[0]); $knownHarmless.Add(@{ Pattern = $kp[0]; Note = $(if ($kp.Count -gt 1) { $kp[1] } else { 'known message' }) }) } catch { }
    }
}
if ($knownHarmless.Count -eq 0) {
    $knownHarmless.Add(@{ Pattern = 'CopyandUpdatePatchInstallLocation'; Note = 'Known Patch Manager message in CopyandUpdatePatchInstallLocation (index out of range) - no effect on the patch result' })
    $knownHarmless.Add(@{ Pattern = 'Could not locate the programfile using component guid'; Note = 'Patch Manager lookup for a component that is not installed here - no effect on the patch result' })
}
$script:knownSeen = New-Object System.Collections.Generic.List[object]
function Get-KnownNote([string]$Msg) {
    foreach ($k in $knownHarmless) {
        if ($Msg -match $k.Pattern) {
            $note = $k.Note
            if ($Msg -match 'component guid (\{[^}]+\}) and product guid (\{[^}]+\})') { $note = "$note (component $($Matches[1]), product $($Matches[2]))" }
            $hit = $null
            foreach ($x in $script:knownSeen) { if ($x.Note -eq $k.Note) { $hit = $x } }
            if ($hit) { $hit.Count++ }
            else {
                $short = if ($Msg.Length -gt 220) { $Msg.Substring(0, 220) + '...' } else { $Msg }
                $script:knownSeen.Add(@{ T = (Get-Date).ToString('HH:mm:ss'); Text = $short; Note = $k.Note; Count = 1 })
            }
            return $note
        }
    }
    return $null
}
$script:lastProgress = Get-Date
$script:lastCompText = 'none yet'

# ------------------------------------------------------------------
# Output
# ------------------------------------------------------------------
function Write-Out([string]$Line, [string]$Color = 'Gray') {
    Write-Host $Line -ForegroundColor $Color
    Add-Content -Path $monitorLog -Value $Line -ErrorAction SilentlyContinue
}

function Add-Ev([TimeSpan]$T, [string]$Src, [string]$Lvl, [string]$Msg) {
    if ($Lvl -eq 'FAIL') { $kn = Get-KnownNote $Msg; if ($kn) { $Lvl = 'NOTE'; $Msg = "$Msg  [known message: $kn]" } }
    if ($Lvl -eq 'FAIL') { $script:failLines.Add(('{0}  [{1}]  {2}' -f $T.ToString('hh\:mm\:ss'), $Src, $Msg)) }
    $script:seq++
    $script:pending.Add([pscustomobject]@{ T = $T; Seq = $script:seq; Src = $Src; Lvl = $Lvl; Msg = $Msg })
}

function Flush-Ev {
    if ($script:pending.Count -eq 0) { return }
    foreach ($e in ($script:pending | Sort-Object T, Seq)) {
        $tag   = switch ($e.Lvl) { 'OK' {'[PASS]'} 'FAIL' {'[FAIL]'} 'WARN' {'[WARN]'} 'NOTE' {'[NOTE]'} 'STEP' {'[STEP]'} 'DIM' {'[INFO]'} default {'[INFO]'} }
        $color = switch ($e.Lvl) { 'OK' {'Green'} 'FAIL' {'Red'} 'WARN' {'Yellow'} 'NOTE' {'DarkYellow'} 'STEP' {'Cyan'} 'DIM' {'DarkGray'} default {'Gray'} }
        Write-Out ('{0} [{1}] {2} {3}' -f $e.T.ToString('hh\:mm\:ss'), $e.Src.PadRight(3), $tag, $e.Msg) $color
    }
    $script:pending.Clear()
}

function Now-T { return (Get-Date).TimeOfDay }

function Fmt-Dur($span) {
    if ($null -eq $span) { return '' }
    return ('{0}m{1:D2}s' -f [int][math]::Floor($span.TotalMinutes), $span.Seconds)
}

function Add-Failure([string]$What) {
    if (Get-KnownNote $What) { return }      # known harmless message - never a failure
    if (-not $script:failures.Contains($What)) { $script:failures.Add($What) }
}

# Two patches can share a display name (e.g. System Monitor Agent and
# Manager), so results are kept as a list and looked up from the end.
function Find-LastPatch([string]$Name) {
    for ($i = $script:patchList.Count - 1; $i -ge 0; $i--) {
        if ($script:patchList[$i].Name -eq $Name) { return $script:patchList[$i] }
    }
    return $null
}

function Fmt-Short($span) {
    if ($null -eq $span) { return '-' }
    if ($span.TotalSeconds -lt 1) { return '<1s' }
    if ($span.TotalSeconds -lt 60) { return ('{0}s' -f [int][math]::Floor($span.TotalSeconds)) }
    if ($span.TotalHours -lt 1) { return ('{0}m {1:D2}s' -f [int][math]::Floor($span.TotalMinutes), $span.Seconds) }
    return ('{0}h {1:D2}m' -f [int][math]::Floor($span.TotalHours), $span.Minutes)
}

# ------------------------------------------------------------------
# Log discovery
# ------------------------------------------------------------------
function Get-SearchRoots {
    $roots = @()
    if ($PatchLogRoot) { $roots += $PatchLogRoot }
    foreach ($cf in @($env:CommonProgramW6432, $env:CommonProgramFiles, ${env:CommonProgramFiles(x86)})) {
        if ($cf) { $roots += (Join-Path $cf 'ArchestrA\Install\WWPatches') }
    }
    if ($env:TEMP) { $roots += (Join-Path $env:TEMP 'WWPatches') }
    # Other users' temp folders (e.g. when TestAgent runs as another account).
    # Temp\<session number>\WWPatches is where an RDP session extracts to.
    if (Test-Path 'C:\Users') {
        $userTemps = Get-Item -Path 'C:\Users\*\AppData\Local\Temp\WWPatches',
                                    'C:\Users\*\AppData\Local\Temp\?\WWPatches',
                                    'C:\Users\*\AppData\Local\Temp\??\WWPatches' -ErrorAction SilentlyContinue
        foreach ($u in @($userTemps)) { if ($u.PSIsContainer) { $roots += $u.FullName } }
    }
    return @($roots | Where-Object { $_ -and (Test-Path $_) } | Select-Object -Unique)
}

function Find-NewestLog([string]$NameRegex) {
    $found = foreach ($root in (Get-SearchRoots)) {
        Get-ChildItem -Path $root -Recurse -File -Filter '*.log' -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -match $NameRegex -and $_.LastWriteTime -ge $since }
    }
    return ($found | Sort-Object LastWriteTime -Descending | Select-Object -First 1)
}

# ------------------------------------------------------------------
# Incremental reader: returns only complete new lines since last call.
# Shared read, so the installer can keep writing.
# ------------------------------------------------------------------
function Read-NewLines($State, $File) {
    if ($State.Path -ne $File.FullName) {
        if ($State.Path) { Add-Ev (Now-T) 'MON' 'DIM' "Following newer log: $($File.Name)" }
        $State.Path = $File.FullName; $State.Pos = 0; $State.Rem = ''
    }
    $buf = $null; $read = 0
    try {
        $fs = [IO.File]::Open($File.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read,
                              [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete)
    } catch { return @() }
    try {
        $len = $fs.Length
        if ($len -lt $State.Pos) { $State.Pos = 0; $State.Rem = '' }   # file was replaced
        if ($len -le $State.Pos) { return @() }
        $count = [int]($len - $State.Pos)
        $buf = New-Object byte[] $count
        $fs.Position = $State.Pos
        while ($read -lt $count) {
            $n = $fs.Read($buf, $read, $count - $read)
            if ($n -le 0) { break }
            $read += $n
        }
    } finally { $fs.Close() }

    $offset = 0
    if ($State.Pos -eq 0 -and $read -ge 2) {
        if ($buf[0] -eq 0xFF -and $buf[1] -eq 0xFE) { $State.Enc = [Text.Encoding]::Unicode; $offset = 2 }
        elseif ($read -ge 3 -and $buf[0] -eq 0xEF -and $buf[1] -eq 0xBB -and $buf[2] -eq 0xBF) { $State.Enc = [Text.Encoding]::UTF8; $offset = 3 }
    }
    $use = $read - $offset
    if ($State.Enc -eq [Text.Encoding]::Unicode -and ($use % 2) -eq 1) { $use-- }   # keep UTF-16 pairs whole
    if ($use -le 0) { return @() }

    $text = $State.Rem + $State.Enc.GetString($buf, $offset, $use)
    $State.Pos += ($offset + $use)
    $parts = $text -split "`r?`n"
    $script:lastProgress = Get-Date       # the log is still growing
    $State.Rem = $parts[$parts.Count - 1]
    if ($parts.Count -le 1) { return @() }
    return $parts[0..($parts.Count - 2)]
}

# ------------------------------------------------------------------
# Parsers
# ------------------------------------------------------------------
$phaseNames = @{
    MultiLicenseForm   = 'Checking licenses'
    MainForm           = 'Checking which patches apply to this machine'
    CloseTheseAppsForm = 'Closing running applications'
    StopServicesForm   = 'Stopping AVEVA services'
    ProgressForm       = 'Installing patches'
    CompletedForm      = 'Finishing'
}

function Parse-DevLine([string]$Line) {
    if ($Line -notmatch '^(\d{2}):(\d{2}):(\d{2}):(\d{3})\s+(\w+):\s?(.*)$') { return }
    $t   = New-Object TimeSpan 0, ([int]$Matches[1]), ([int]$Matches[2]), ([int]$Matches[3]), ([int]$Matches[4])
    $lvl = $Matches[5]
    $msg = $Matches[6].Trim()
    $script:activity = $true

    if ($msg -match '^Patch: (.+?) is marked for Installation') {
        $n = $Matches[1].Trim()
        if (-not $script:planned.Contains($n)) { $script:planned.Add($n); Add-Ev $t 'PM' 'DIM' "Queued: $n" }
    }
    elseif ($msg -match '^Patch: (.+?) not applicable') {
        $n = $Matches[1].Trim()
        if (-not $script:notApplic.Contains($n)) { $script:notApplic.Add($n); Add-Ev $t 'PM' 'DIM' "Not applicable on this machine: $n" }
    }
    elseif ($msg -match 'No Applicable Patches value is True') {
        $script:noApplic = $true
        Add-Ev $t 'PM' 'WARN' 'Patch Manager found no applicable patches for this machine'
    }
    elseif ($msg -match 'is any Exception found True') {
        Add-Ev $t 'PM' 'WARN' 'Patch Manager reported an exception during preparation'
    }
    elseif ($msg -match 'Creating an Instance for the form (\w+)') {
        $f = $Matches[1]
        if ($phaseNames.ContainsKey($f)) { Add-Ev $t 'PM' 'STEP' $phaseNames[$f] }
    }
    elseif ($msg -match 'Patch path (.+?) is calling for installation') {
        $p = $Matches[1]
        $parts = $p -split '\\'
        $script:curFile  = if ($parts.Count -ge 2) { $parts[-2] + '\' + $parts[-1] } else { $p }
        $script:curStart = $t
        Add-Ev $t 'PM' 'STEP' "Installing $($script:curFile)"
    }
    elseif ($msg -match 'Successfully installed patch (.+?),\s*return code (-?\d+)') {
        $n = $Matches[1].Trim(); $rc = [int]$Matches[2]
        $dur = if ($script:curStart) { $t - $script:curStart } else { $null }
        $ok  = $okCodes -contains $rc
        $rec = @{ Name = $n; Code = $rc; Ok = $ok; Reboot = ($rc -eq 3010 -or $rc -eq 1641); Duration = $dur; File = $script:curFile; Finished = $t }
        $script:patchList.Add($rec)
        $script:lastProgress = Get-Date
        $script:lastCompText = "$n at $($t.ToString('hh\:mm'))"
        if ($rec.Reboot -and -not $script:rebootBy.Contains($n)) { $script:rebootBy.Add($n) }
        if ($ok) { Add-Ev $t 'PM' 'OK' ("Installed {0} (return code {1}, {2})" -f $n, $rc, (Fmt-Dur $dur)) }
        else     { Add-Ev $t 'PM' 'FAIL' ("{0} returned {1}" -f $n, (Explain $rc)); Add-Failure "Patch $n returned $(Explain $rc)" }
        $script:curStart = $null
    }
    elseif ($msg -match '^Patch (.+?) installation requires reboot of machine$') {
        $n = $Matches[1].Trim()
        $last = Find-LastPatch $n
        if ($last) { $last.Reboot = $true }
        if (-not $script:rebootBy.Contains($n)) { $script:rebootBy.Add($n); Add-Ev $t 'PM' 'INFO' "Reboot needed after: $n" }
    }
    elseif ($msg -match '^Patch .+ installed,\s+return code' -or $msg -match 'requires reboot of machine, return code') {
        # same result as the "Successfully installed" line - skip duplicate
    }
    elseif ($msg -match '(?i)(failed to install|installation failed|install(ation)? of patch .* failed|patch (.+?) failed)') {
        Add-Ev $t 'PM' 'FAIL' $msg; Add-Failure $msg
    }
    elseif ($msg -match 'Processing the program:\s*(\S+)') {
        $script:curProg = $Matches[1]; $script:curProgRc = $null
        Add-Ev $t 'PM' 'STEP' "Post-install step: $($script:curProg)"
    }
    elseif ($msg -match '^ErrorCode:(-?\d+)') {
        $script:curProgRc = [int]$Matches[1]
    }
    elseif ($msg -match '^Result:(True|False)') {
        $prog = if ($script:curProg) { $script:curProg } else { 'post-install step' }
        if ($Matches[1] -eq 'True') {
            $script:stepList.Add(@{ Name = $prog; Finished = $t; Code = $script:curProgRc; Ok = $true })
            Add-Ev $t 'PM' 'OK' "Post-install step done: $prog"
        } else {
            $script:stepList.Add(@{ Name = $prog; Finished = $t; Code = $script:curProgRc; Ok = $false })
            Add-Ev $t 'PM' 'FAIL' "Post-install step FAILED: $prog (ErrorCode $($script:curProgRc))"
            Add-Failure "Post-install step $prog failed (ErrorCode $($script:curProgRc))"
        }
    }
    elseif ($msg -match '^Reboot required is (.+)$') {
        Add-Ev $t 'PM' 'INFO' "Patch Manager: reboot required is $($Matches[1])"
    }
    elseif ($lvl -eq 'Error') {
        $short = if ($msg.Length -gt 220) { $msg.Substring(0, 220) + '...' } else { $msg }
        $known = Get-KnownNote $msg
        if ($known) { Add-Ev $t 'PM' 'NOTE' $known }
        else        { Add-Ev $t 'PM' 'FAIL' $short; Add-Failure "Patch Manager error: $short" }
    }
    elseif ($lvl -eq 'Warning') {
        $short = if ($msg.Length -gt 220) { $msg.Substring(0, 220) + '...' } else { $msg }
        $known = Get-KnownNote $msg
        if ($known) { Add-Ev $t 'PM' 'NOTE' $known }
        else        { Add-Ev $t 'PM' 'WARN' $short; $script:warnList.Add(@{ T = $t; Text = $short }) }
    }
}

function Parse-MainLine([string]$Line) {
    if ($Line -notmatch '^(\d{2}):(\d{2}):(\d{2})\s+(.*)$') { return }
    $t = New-Object TimeSpan ([int]$Matches[1]), ([int]$Matches[2]), ([int]$Matches[3])
    $msg = $Matches[4].Trim()
    $script:activity = $true
    if ($msg -match '/prodname="([^"]+)"') { $script:product = $Matches[1] }
    if ($msg -match '^Starting Patch Manager')                { Add-Ev $t 'PM' 'STEP' 'Patch Manager started' }
    elseif ($msg -match '^Launching .*PatchManagerUI\.exe')   { Add-Ev $t 'PM' 'INFO' 'Patch Manager UI launched (silent mode)' }
    elseif ($msg -match '^Exiting Patch Manager')             { $script:pmExited = $true; Add-Ev $t 'PM' 'STEP' 'Patch Manager exited' }
    elseif ($msg -match '(?i)\b(error|failed|exception)\b')  {
        $known = Get-KnownNote $msg
        if ($known) { Add-Ev $t 'PM' 'NOTE' $known } else { Add-Ev $t 'PM' 'WARN' $msg }
    }
}

function Parse-MsiLine([string]$Line) {
    # cheap pre-filter: the MSI log can have 200k+ lines
    if (-not ($Line.Contains('Windows Installer') -or $Line.Contains('Product:') -or $Line.Contains('Return value 3.'))) { return }
    $t = $script:lastMsiT
    if ($Line -match '\[(\d{2}):(\d{2}):(\d{2}):(\d{3})\]') {
        $t = New-Object TimeSpan 0, ([int]$Matches[1]), ([int]$Matches[2]), ([int]$Matches[3]), ([int]$Matches[4])
        $script:lastMsiT = $t
    }
    if ($null -eq $t) { $t = Now-T }
    $script:activity = $true

    if ($Line -match 'Windows Installer (installed an update|installed the product|removed an update|removed the product)\. Product Name: (.+?)\. Product Version: .*?status: (-?\d+)') {
        $n = $Matches[2].Trim(); $st = [int]$Matches[3]
        $script:msiResults[$n] = $st
        if ($okCodes -contains $st) { Add-Ev $t 'MSI' 'OK' ("{0}: {1} (status {2})" -f $n, $Matches[1], $st) }
        else { Add-Ev $t 'MSI' 'FAIL' ("{0}: {1} FAILED (status {2})" -f $n, $Matches[1], $st); Add-Failure "MSI $n status $st" }
    }
    elseif ($Line -match 'Windows Installer requires a system restart\. Product Name: (.+?)\. Product Version') {
        $n = $Matches[1].Trim()
        Add-Ev $t 'MSI' 'INFO' "Restart requested by $n"
        if (-not $script:rebootBy.Contains("MSI: $n")) { $script:rebootBy.Add("MSI: $n") }
    }
    elseif ($Line -match 'Product: (.+?) -- (.*)$' -and $Matches[2] -match '(?i)fail') {
        Add-Ev $t 'MSI' 'FAIL' ("{0}: {1}" -f $Matches[1].Trim(), $Matches[2].Trim()); Add-Failure "MSI $($Matches[1].Trim()): $($Matches[2].Trim())"
    }
    elseif ($Line -match 'Action ended [\d:]+: (\w+)\. Return value 3\.') {
        Add-Ev $t 'MSI' 'FAIL' "MSI action failed: $($Matches[1])"; Add-Failure "MSI action $($Matches[1]) failed"
    }
}

function Poll-Events {
    try {
        $events = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'MsiInstaller'; StartTime = $since } -ErrorAction Stop
        $script:evtReadable = $true
    } catch {
        if ($_.FullyQualifiedErrorId -like 'NoMatchingEventsFound*') { $script:evtReadable = $true }
        return
    }
    foreach ($e in ($events | Sort-Object RecordId)) {
        if (-not $script:seenEvents.Add([long]$e.RecordId)) { continue }
        $msg = [string]$e.Message
        $n = ''
        if ($msg -match 'Product Name: (.+?)\. Product Version') { $n = $Matches[1].Trim() }
        elseif ($msg -match 'Product: (.+?) --') { $n = $Matches[1].Trim() }
        $st = $null
        if ($msg -match 'status: (-?\d+)') { $st = [int]$Matches[1] }
        $failed = ($msg -match '(?i)\bfailed\b') -or ($null -ne $st -and -not ($okCodes -contains $st))
        $t = $e.TimeCreated.TimeOfDay
        $first = ($msg -split '[\r\n]')[0]
        if ($first.Length -gt 200) { $first = $first.Substring(0, 200) + '...' }
        if ($failed) {
            $script:evtErrors++
            Add-Ev $t 'EVT' 'FAIL' "Event $($e.Id): $first"; Add-Failure "Event $($e.Id): $first"
        }
        elseif ($n -and -not $script:msiResults.Contains($n) -and $null -ne $st) {
            # only show successes the MSI log has not already reported
            Add-Ev $t 'EVT' 'OK' "Event $($e.Id): $n (status $st)"
        }
    }
}

function Poll-All {
    $dev = Find-NewestLog '^PatchManagerDeveloper\d+\.log$'
    if ($dev) { foreach ($l in (Read-NewLines $script:readers.Dev $dev)) { Parse-DevLine $l } }
    $main = Find-NewestLog '^PatchManager\d+\.log$'
    if ($main) { foreach ($l in (Read-NewLines $script:readers.Main $main)) { Parse-MainLine $l } }
    $msi = Find-NewestLog '^MSIandMSP\d+\.log$'
    if ($msi) { foreach ($l in (Read-NewLines $script:readers.Msi $msi)) { Parse-MsiLine $l } }
    Poll-Events
    Flush-Ev
}

# ------------------------------------------------------------------
# Start
# ------------------------------------------------------------------
Write-Out '=================================================================' 'Cyan'
Write-Out "PATCH INSTALL MONITOR - $env:COMPUTERNAME" 'Cyan'
Write-Out "Started  : $($startTime.ToString('yyyy-MM-dd HH:mm:ss'))"
if ($SetupExe) { Write-Out "Setup    : $SetupExe" }
if ($ResponseFile) { Write-Out "Response : $ResponseFile" }
Write-Out "Timeout  : $TimeoutMinutes min | Poll: ${PollSeconds}s"
Write-Out "Log      : $monitorLog"
Write-Out '=================================================================' 'Cyan'

$proc = $null
$setupRc = $null
if ($SetupExe) {
    if (-not (Test-Path $SetupExe)) { Write-Out "[FAIL] Setup not found: $SetupExe" 'Red'; exit 1 }
    $argList = @('/silentnoreboot')
    if ($ResponseFile) { $argList += ('"' + $ResponseFile + '"') }
    $argList += '/skipconfigurator'
    try {
        $proc = Start-Process -FilePath $SetupExe -ArgumentList $argList -WorkingDirectory (Split-Path $SetupExe) -PassThru -ErrorAction Stop
        $null = $proc.Handle   # keep a handle so ExitCode is readable later
        Add-Ev (Now-T) 'MON' 'STEP' ("Setup started (PID {0}): {1} {2}" -f $proc.Id, (Split-Path $SetupExe -Leaf), ($argList -join ' '))
    } catch {
        Write-Out "[FAIL] Could not start setup: $($_.Exception.Message)" 'Red'; exit 1
    }
}
Flush-Ev

# ------------------------------------------------------------------
# Main loop
# ------------------------------------------------------------------
$timedOut   = $false
$stopReason = ''
$exitedAt   = $null
$quietSince = $null
$lastBeat   = Get-Date

while ($true) {
    Poll-All

    $uiRunning = @(Get-Process -Name 'PatchManagerUI' -ErrorAction SilentlyContinue).Count -gt 0

    if ($proc) {
        if ($proc.HasExited -and -not $exitedAt) {
            $exitedAt = Get-Date
            $setupRc = $proc.ExitCode
            Add-Ev (Now-T) 'MON' 'INFO' "Setup process exited with code $setupRc"
            Flush-Ev
        }
        if ($exitedAt -and -not $uiRunning -and ($script:pmExited -or ((Get-Date) - $exitedAt).TotalSeconds -ge 60)) { break }
    } else {
        if ($script:pmExited -and -not $uiRunning) { break }
        if ($script:activity -and -not $uiRunning) {
            if (-not $quietSince) { $quietSince = Get-Date }
            elseif (((Get-Date) - $quietSince).TotalSeconds -ge 90) { break }
        } else { $quietSince = $null }
    }

    if ((Get-Date) -ge $deadline) {
        $timedOut = $true; $stopReason = "Time limit of $TimeoutMinutes min reached; last patch: $($script:lastCompText)"; break
    }
    if (((Get-Date) - $script:lastProgress).TotalMinutes -ge $StallMinutes -and -not ($proc -and $proc.HasExited)) {
        $timedOut = $true; $stopReason = "No progress for $StallMinutes min; last patch: $($script:lastCompText)"; break
    }

    if (((Get-Date) - $lastBeat).TotalSeconds -ge 60) {
        $el = Fmt-Dur ((Get-Date) - $startTime)
        $doneN = $script:patchList.Count
        $cur = if ($script:curFile -and $script:curStart) { " | current: $($script:curFile)" } else { '' }
        Add-Ev (Now-T) 'MON' 'DIM' ("Running {0} | patches done {1}/{2}{3}" -f $el, $doneN, $script:planned.Count, $cur)
        Flush-Ev
        $lastBeat = Get-Date
    }
    Start-Sleep -Seconds $PollSeconds
}

Start-Sleep -Seconds 2
Poll-All    # catch the last lines

if ($timedOut) {
    Add-Ev (Now-T) 'MON' 'WARN' $stopReason
    # Setup may be just finishing - give it one more minute to exit
    if ($proc -and -not $proc.HasExited) { [void]$proc.WaitForExit(60000); Poll-All }
    if ($proc -and $proc.HasExited -and $null -eq $setupRc) { $setupRc = $proc.ExitCode }
    $patchBad = @($script:patchList | Where-Object { -not $_.Ok }).Count
    if ($null -ne $setupRc -and ($okCodes -contains $setupRc) -and $patchBad -eq 0) {
        # Rule: Setup.exe has the last word
        Add-Ev (Now-T) 'MON' 'OK' "Setup returned $(Explain $setupRc) - counted as successful (the time limit was reached, but Setup finished OK)"
        $timedOut = $false
        $stopReason = "Setup finished OK ($setupRc) as the time limit was reached"
    }
    Flush-Ev
}

# ------------------------------------------------------------------
# Checks after the run
# ------------------------------------------------------------------
if (-not $timedOut) {
    foreach ($n in $script:planned) {
        if (-not (Find-LastPatch $n)) { $script:missing.Add($n); Add-Failure "Patch $n was queued but has no install result" }
    }
}
if ($null -ne $setupRc -and -not ($okCodes -contains $setupRc)) { Add-Failure "Setup exit code $(Explain $setupRc)" }
if ($setupRc -eq 3010 -or $setupRc -eq 1641) { if (-not $script:rebootBy.Contains('Setup')) { $script:rebootBy.Add('Setup') } }

$okCount   = @($script:patchList | Where-Object { $_.Ok }).Count
$rebootReq = $script:rebootBy.Count -gt 0

# ------------------------------------------------------------------
# Copy patch logs for TestAgent collection
# ------------------------------------------------------------------
$copyDir = Join-Path $LogDir "PatchLogs_$stamp"
$copied = 0
foreach ($rx in @('^PatchManagerDeveloper\d+\.log$', '^PatchManager\d+\.log$', '^PatchManagerUser\d+\.log$',
                  '^PatchManagerCleaner\d+\.log$', '^MSIandMSP\d+\.log$')) {
    $f = Find-NewestLog $rx
    if ($f) {
        New-Item -ItemType Directory -Force -Path $copyDir -ErrorAction SilentlyContinue | Out-Null
        Copy-Item -Path $f.FullName -Destination $copyDir -Force -ErrorAction SilentlyContinue
        $copied++
    }
}

# ------------------------------------------------------------------
# Summary
# ------------------------------------------------------------------
$end = Get-Date
$patchBadList = @($script:patchList | Where-Object { -not $_.Ok })
if ($patchBadList.Count -gt 0)         { $result = 'FAILED';                    $rc = 1;    $rcColor = 'Red';    $status = 'Failed'
                                         $reason = (@($patchBadList | ForEach-Object { "$($_.Name): $(Explain $_.Code)" }) -join '; ') }
elseif ($timedOut)                     { $result = 'TIMED OUT';                 $rc = 2;    $rcColor = 'Red';    $status = 'TimedOut'; $reason = $stopReason }
elseif ($script:failures.Count -gt 0)  { $result = 'FAILED';                    $rc = 1;    $rcColor = 'Red';    $status = 'Failed';   $reason = $script:failures[0] }
elseif ($okCount -eq 0)                { $result = 'NOTHING INSTALLED';         $rc = 3;    $rcColor = 'Yellow'; $status = 'NothingInstalled'; $reason = 'no patch was installed (none applicable, or already installed)' }
elseif ($rebootReq)                    { $result = 'SUCCESS - REBOOT REQUIRED'; $rc = 3010; $rcColor = 'Green';  $status = 'SuccessReboot'; $reason = "$okCount patch(es) installed; restart needed" }
else                                   { $result = 'SUCCESS';                   $rc = 0;    $rcColor = 'Green';  $status = 'Success'; $reason = "$okCount patch(es) installed" }

Write-Out ''
Write-Out '=================================================================' 'Cyan'
Write-Out "PATCH INSTALL SUMMARY - $env:COMPUTERNAME" 'Cyan'
Write-Out '=================================================================' 'Cyan'
Write-Out ("Elapsed          : {0}" -f (Fmt-Dur ($end - $startTime)))
if ($null -ne $setupRc) { Write-Out ("Setup exit code  : {0}" -f (Explain $setupRc)) }
if ($stopReason) { Write-Out ("Time limit       : {0}" -f $stopReason) }
Write-Out ("Patches queued   : {0}" -f $script:planned.Count)
Write-Out ("Installed OK     : {0}" -f $okCount)
Write-Out ("Not applicable   : {0}" -f $script:notApplic.Count)
Write-Out ("Reboot required  : {0}" -f $(if ($rebootReq) { 'YES' } else { 'no' }))
Write-Out ''
if ($script:patchList.Count -gt 0) {
    Write-Out 'Patch timeline:'
    $i = 0
    foreach ($p in $script:patchList) {
        $i++
        $state = if ($p.Ok) { 'OK  ' } else { 'FAIL' }
        $rb = if ($p.Reboot) { ' [reboot]' } else { '' }
        Write-Out ('  [{0:D2}] {1}  {2,-7} rc={3,-5} {4}{5}' -f $i, $state, (Fmt-Dur $p.Duration), $p.Code, $p.Name, $rb) $(if ($p.Ok) { 'Green' } else { 'Red' })
    }
    Write-Out ''
}
if ($script:stepList.Count -gt 0) {
    Write-Out 'Post-install steps:'
    foreach ($s in $script:stepList) {
        $txt = if ($s.Ok) { 'OK' } else { "FAILED (ErrorCode $($s.Code))" }
        Write-Out ("  {0,-28} {1}" -f $s.Name, $txt) $(if ($s.Ok) { 'Green' } else { 'Red' })
    }
    Write-Out ''
}
if ($script:msiResults.Count -gt 0) {
    $msiBad = @($script:msiResults.Values | Where-Object { -not ($okCodes -contains $_) }).Count
    if ($msiBad -eq 0) { Write-Out ("Windows Installer results: {0} products, all OK" -f $script:msiResults.Count) 'Green' }
    else               { Write-Out ("Windows Installer results: {0} products, {1} FAILED" -f $script:msiResults.Count, $msiBad) 'Red' }
}
if ($script:knownSeen.Count -gt 0) {
    Write-Out ("Known messages (safe to ignore): {0}" -f $script:knownSeen.Count) 'DarkYellow'
    foreach ($k in $script:knownSeen) { Write-Out ("  - {0}{1}" -f $k.Note, $(if ($k.Count -gt 1) { " (x$($k.Count))" } else { '' })) 'DarkYellow' }
}
if ($script:failures.Count -gt 0) {
    Write-Out ''
    Write-Out 'FAILURES:' 'Red'
    foreach ($f in $script:failures) { Write-Out "  - $f" 'Red' }
}
Write-Out ''
# ------------------------------------------------------------------
# Result file + HTML report (New-InstallReport.ps1 next to this script)
# ------------------------------------------------------------------
if (-not $ResultFile) { $ResultFile = Join-Path $LogDir "PatchResult_$stamp.json" }
$htmlFile = Join-Path (Split-Path $ResultFile) (([IO.Path]::GetFileNameWithoutExtension($ResultFile) -replace '^PatchResult', 'PatchReport') + '.html')
if ($htmlFile -eq $ResultFile) { $htmlFile = $ResultFile + '.html' }

$build = ''
if ($SetupExe -match '\\([^\\]+)\\Deliverables\\') { $build = $Matches[1] }
$product = $script:product
if (-not $product -and $script:readers.Dev.Path) { $product = Split-Path (Split-Path $script:readers.Dev.Path) -Leaf }

$items = @()
foreach ($p in $script:patchList) {
    $items += [pscustomobject]@{
        name = $p.Name; sub = $p.File; state = $(if ($p.Ok) { 'ok' } else { 'fail' }); code = "$($p.Code)"; codeText = $(if ($codeText.ContainsKey("$($p.Code)")) { $codeText["$($p.Code)"] } else { '' })
        finished = $p.Finished.ToString('hh\:mm\:ss'); took = (Fmt-Short $p.Duration); reboot = [bool]$p.Reboot
    }
}
foreach ($m in $script:missing) {
    $items += [pscustomobject]@{ name = $m; sub = 'queued, no install result'; state = 'fail'; code = '-'; finished = '-'; took = '-'; reboot = $false }
}
$steps = @(foreach ($s in $script:stepList) {
    [pscustomobject]@{ name = $s.Name; finished = $s.Finished.ToString('hh\:mm\:ss'); code = "$($s.Code)"; state = $(if ($s.Ok) { 'ok' } else { 'fail' }) }
})

$patchBad = @($script:patchList | Where-Object { -not $_.Ok }).Count + $script:missing.Count
$msiBadN  = @($script:msiResults.Values | Where-Object { -not ($okCodes -contains $_) }).Count
$checks = @(
    $(if ($script:patchList.Count -eq 0) { [pscustomobject]@{ name = 'Patch Manager log'; text = 'no patch results found'; state = 'warn' } }
      else { [pscustomobject]@{ name = 'Patch Manager log'; text = ('{0} of {1} return code 0 / 3010' -f ($script:patchList.Count - @($script:patchList | Where-Object { -not $_.Ok }).Count), ($script:patchList.Count + $script:missing.Count)); state = $(if ($patchBad -gt 0) { 'fail' } else { 'ok' }) } }),
    $(if ($script:msiResults.Count -eq 0) { [pscustomobject]@{ name = 'Windows Installer log'; text = 'no MSI results found'; state = 'warn' } }
      else { [pscustomobject]@{ name = 'Windows Installer log'; text = ('{0} of {1} products status 0' -f ($script:msiResults.Count - $msiBadN), $script:msiResults.Count); state = $(if ($msiBadN -gt 0) { 'fail' } else { 'ok' }) } }),
    $(if (-not $script:evtReadable) { [pscustomobject]@{ name = 'Event Viewer'; text = 'not readable on this machine'; state = 'skip' } }
      else { [pscustomobject]@{ name = 'Event Viewer'; text = ('{0} MsiInstaller error(s)' -f $script:evtErrors); state = $(if ($script:evtErrors -gt 0) { 'fail' } else { 'ok' }) } })
)

$details = @()
if ($script:failures.Count -gt 0 -or $timedOut) {
    $lines = @()
    if ($timedOut) { $lines += "$stopReason - the patch may still be running." }
    $lines += @($script:failures | Select-Object -First 8)
    $ev = @($script:failLines | Select-Object -Unique | Select-Object -First 8)
    if ($ev.Count -gt 0) { $lines += ''; $lines += 'Evidence from the logs:'; $lines += $ev }
    $details += [pscustomobject]@{ title = $(if ($timedOut) { 'Patch install did not finish in time' } else { "$($script:failures.Count) problem(s) found" }); lines = $lines }
}

$logs = @([pscustomobject]@{ name = 'Monitor timeline'; path = $monitorLog })
if ($BatchLog) { $logs += [pscustomobject]@{ name = 'Batch log'; path = $BatchLog } }
if ($copied -gt 0) { $logs += [pscustomobject]@{ name = 'Patch installer logs'; path = "$copyDir\  ($copied files)" } }

$resultObj = [pscustomobject]@{
    type = 'patch'; product = $product; machine = $env:COMPUTERNAME; build = $build
    dateText = $startTime.ToString('dd MMM yyyy', [Globalization.CultureInfo]::InvariantCulture)
    startedText = $startTime.ToString('dd MMM yyyy HH:mm:ss', [Globalization.CultureInfo]::InvariantCulture)
    finishedText = $end.ToString('dd MMM yyyy HH:mm:ss', [Globalization.CultureInfo]::InvariantCulture)
    duration = (Fmt-Short ($end - $startTime))
    durationHms = ('{0:D2}:{1:D2}:{2:D2}' -f [int][math]::Floor(($end - $startTime).TotalHours), ($end - $startTime).Minutes, ($end - $startTime).Seconds)
    status = $status; reason = $reason; stopReason = $stopReason
    componentsOk = $okCount; componentsTotal = $script:patchList.Count
    setupCodeText = $(if ($null -ne $setupRc) { Explain $setupRc } else { '' })
    knownWarnings = @(foreach ($k in $script:knownSeen) { [pscustomobject]@{ time = "$($k.T)"; text = $k.Text; note = $k.Note; count = $k.Count } })
    result = $result; exitCode = "$rc"; setupExitCode = $(if ($null -ne $setupRc) { "$setupRc" } else { '' })
    reboot = [bool]$rebootReq; rebootCount = @($items | Where-Object { $_.reboot }).Count
    items = $items; notApplicable = @($script:notApplic); steps = $steps; phases = @()
    checks = $checks; failureDetails = $details
    warnings = @(foreach ($w in $script:warnList) { [pscustomobject]@{ time = $w.T.ToString('hh\:mm\:ss'); text = $w.Text } })
    logs = $logs; htmlFile = $htmlFile
    generatedBy = 'Monitor-PatchInstall.ps1'
    sources = 'PatchManagerDeveloper, PatchManager and MSIandMSP logs, and MsiInstaller events in Event Viewer'
    legend = 'Exit codes: <b>0</b> success &middot; <b>10</b> success, restart needed (only with /exit10) &middot; <b>1</b> patch failed or nothing installed &middot; <b>2</b> timed out, may still be running &middot; <b>3</b> something missing &middot; <b>4</b> patch OK, Configurator failed'
}
try {
    $resultObj | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $ResultFile -Encoding UTF8
    $renderer = Join-Path $PSScriptRoot 'New-InstallReport.ps1'
    if (Test-Path $renderer) { & $renderer -ResultJson $ResultFile }
    else { Write-Out "[WARN] New-InstallReport.ps1 not found next to this script - HTML report not created" 'Yellow' }
} catch {
    Write-Out "[WARN] Could not write the report: $($_.Exception.Message)" 'Yellow'
}

if ($copied -gt 0) { Write-Out "Patch logs copied to: $copyDir" }
Write-Out "Monitor log        : $monitorLog"
Write-Out '=================================================================' 'Cyan'
Write-Out ("Monitor result: {0} (monitor exit code {1})" -f $result, $rc) $rcColor
Write-Out '=================================================================' 'Cyan'
exit $rc
