<#
.SYNOPSIS
    Monitors a silent AVEVA System Platform install in real time and writes
    an email-ready HTML report at the end.

.DESCRIPTION
    Sources (only files/events from this run):
      [ILOG] ILog*.log  - prerequisites, Configurator launch, post-install
                          config steps, Setup.exe final return value
      [MSI ] MSI*.log   - one result per product. ALL MSI logs of the run
                          are read (not only the newest), each from where
                          it was last read.
      [EVT ] Event Viewer, Application, MsiInstaller - install failures and
                          anything the MSI logs did not show

    Product results come from the line
      "Windows Installer installed the product. Product Name: X ... status: N"
    which carries both the name and the result. (The product name in the
    property dump is written AFTER InstallFinalize, so pairing those two
    lines labels each result with the previous product.)

    At the end it writes <LogDir>\InstallResult_<time>.json and, through
    New-InstallReport.ps1 (same folder), <LogDir>\InstallReport_<time>.html
    plus InstallReport_Latest.html.

.PARAMETER InstallRoot
    Root folder containing {GUID} subfolders with log files.

.EXAMPLE
    .\Monitor-SilentInstall.ps1 -PollSeconds 15 -TimeoutMinutes 120

.NOTES
    Rules:
      - Setup.exe has the last word: if it returns 0, 3010 or 1641 and no
        component failed, the install is a success - even when the time
        limit was reached at the same moment.
      - Two phases. Phase 1 "installing components": -StallMinutes without
        progress (default 25) stops the watch. Phase 2 "finishing" (all
        expected components in, or Setup/FormLoader still alive after the
        first component, and none failed): no-progress rule off; wait for
        Setup.exe to exit up to -TimeoutMinutes in total (default 50).
        Progress = a new component, a new event, an install log growing, or
        Setup/msiexec using CPU.
      - Total limit reached while Setup is still running and every component
        installed: status InstalledSetupStillRunning (exit 5), nothing else run.
      - Events: only those written after Setup.exe started; repeats collapse
        to one line with a count. An event is a FAIL only when it matches
        KnownInstallFailures.txt (or the built-in list).
      - Known harmless messages (KnownInstallMessages.txt next to this
        script) are shown as WARN with a note, never as FAIL.
    Exit codes: 0 = installed, 3010 = installed, restart needed, 1 = failed,
                2 = timed out / no progress (install may still be running),
                5 = all components installed, Setup.exe still finishing.
#>
param(
    [string]$InstallRoot = "C:\Program Files (x86)\Common Files\ArchestrA\Install",
    [int]$PollSeconds = 5,
    [int]$TimeoutMinutes = 50,
    [int]$StallMinutes = 25,
    [int]$ExpectedComponents = 0,
    [string]$KnownMessagesFile,
    [string]$KnownFailuresFile,
    [string]$LogDir = 'C:\InstallLogs',
    [string]$ResultFile,
    [string]$BuildPath,
    [string]$ResponseFile,
    [string]$BatchLog
)

$ErrorActionPreference = 'Continue'
$startTime = Get-Date
$since     = $startTime.AddMinutes(-5)      # batch waits ~2 min before starting the monitor
$deadline  = $startTime.AddMinutes($TimeoutMinutes)
$stamp     = $startTime.ToString('yyyyMMdd_HHmmss')
New-Item -ItemType Directory -Force -Path $LogDir -ErrorAction SilentlyContinue | Out-Null
$monitorLog = Join-Path $LogDir "InstallMonitor_$stamp.log"
$okCodes = @(0, 3010, 1641)

# ------------------------------------------------------------------
# Error codes in plain words
# ------------------------------------------------------------------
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

# ------------------------------------------------------------------
# Known harmless messages: shown as WARN with a note, never as FAIL.
# File format (one per line):  regex | note      (# = comment)
# ------------------------------------------------------------------
if (-not $KnownMessagesFile) { $KnownMessagesFile = Join-Path $PSScriptRoot 'KnownInstallMessages.txt' }
function Read-KnownMessages([string]$Path) {
    $list = New-Object System.Collections.Generic.List[object]
    if ($Path -and (Test-Path -LiteralPath $Path)) {
        foreach ($kl in (Get-Content -LiteralPath $Path -ErrorAction SilentlyContinue)) {
            $kt = "$kl".Trim()
            if (-not $kt -or $kt.StartsWith('#')) { continue }
            $kp = $kt -split '\s*\|\s*', 2
            try { [void][regex]::new($kp[0]); $list.Add(@{ Pattern = $kp[0]; Note = $(if ($kp.Count -gt 1) { $kp[1] } else { 'known message' }) }) } catch { }
        }
    }
    if ($list.Count -eq 0) {
        # built-in fallback when the file is missing
        $list.Add(@{ Pattern = 'SMS is not configured'; Note = 'SMS/HTTPS not set up on test machines - safe to ignore' })
        $list.Add(@{ Pattern = 'Cannot start service.*License Server Agent'; Note = 'License Server Agent starts after the reboot - safe to ignore' })
        $list.Add(@{ Pattern = 'Translator port number is empty'; Note = 'Translator port is not used in this setup - safe to ignore' })
        $list.Add(@{ Pattern = '\b1618\b|another installation is already in progress'; Note = 'Another install was running briefly; Setup retries - safe to ignore when Setup succeeds' })
    }
    return ,$list
}
$script:known = Read-KnownMessages $KnownMessagesFile
$script:knownSeen = New-Object System.Collections.Generic.List[object]
function Get-Known([string]$Text) {
    foreach ($k in $script:known) { if ($Text -match $k.Pattern) { return $k.Note } }
    return $null
}
function Add-KnownSeen($T, [string]$Text, [string]$Note) {
    foreach ($x in $script:knownSeen) { if ($x.Note -eq $Note) { $x.Count++; return } }
    $script:knownSeen.Add(@{ T = $T; Text = $Text; Note = $Note; Count = 1 })
}

# ------------------------------------------------------------------
# Known failures: the only event texts that count as FAIL.
# File format (one regex per line, # = comment): KnownInstallFailures.txt
# ------------------------------------------------------------------
if (-not $KnownFailuresFile) { $KnownFailuresFile = Join-Path $PSScriptRoot 'KnownInstallFailures.txt' }
function Read-KnownFailures([string]$Path) {
    $list = New-Object System.Collections.Generic.List[string]
    if ($Path -and (Test-Path -LiteralPath $Path)) {
        foreach ($fl in (Get-Content -LiteralPath $Path -ErrorAction SilentlyContinue)) {
            $ft = "$fl".Trim()
            if (-not $ft -or $ft.StartsWith('#')) { continue }
            try { [void][regex]::new($ft); $list.Add($ft) } catch { }
        }
    }
    if ($list.Count -eq 0) {
        $list.Add('Installation operation failed')
        $list.Add('Installation failed')
        $list.Add('error status: (?!0\.|3010\.|1641\.)\d+')
    }
    return ,$list
}
function Test-KnownFailure([string]$Text, $List) {
    foreach ($p in $List) { if ($Text -match $p) { return $true } }
    return $false
}

$hexText = @{
    '0x80070005' = 'access denied'; '0x80070002' = 'file not found'; '0x80070003' = 'path not found'
    '0x800706BA' = 'RPC server unavailable'; '0x80070643' = 'fatal error during installation'
    '0x80070020' = 'file in use by another process'; '0x80070422' = 'service disabled'
}
function Get-HexMeaning([string]$Hex) {
    foreach ($k in $hexText.Keys) { if ($k -eq $Hex) { return $hexText[$k] } }
    return ''
}

function Test-EventSuccess($Evt) {
    return ($Evt.Id -eq 11707) -or ("$($Evt.Message)" -match '(?i)completed successfully|installed successfully|error status: (0|3010|1641)\.')
}

# Adds non-success events at or after $Since to $Groups (key -> group); returns the groups created by this call.
function Group-InstallEvents($Events, [datetime]$Since, $Groups, $FailureList) {
    $created = New-Object System.Collections.Generic.List[object]
    foreach ($e in @($Events | Sort-Object TimeCreated)) {
        if ($e.TimeCreated -lt $Since -or (Test-EventSuccess $e)) { continue }
        $text = ("$($e.Message)" -split '[\r\n]')[0].Trim()
        if ($text.Length -gt 180) { $text = $text.Substring(0, 180) + '...' }
        $hex = if ($text -match '0x[0-9A-Fa-f]{8}') { $Matches[0] } else { '' }
        $key = "$($e.Id)|$($e.ProviderName)|$(if ($hex) { $hex } else { $text })"
        if ($Groups.Contains($key)) {
            $g = $Groups[$key]; $g.Count++
            if ($e.TimeCreated -gt $g.Last) { $g.Last = $e.TimeCreated }
            continue
        }
        $g = @{ Id = $e.Id; Provider = "$($e.ProviderName)"; Text = $text; Hex = $hex; Count = 1
                First = $e.TimeCreated; Last = $e.TimeCreated; IsFailure = (Test-KnownFailure "$($e.Message)" $FailureList) }
        $Groups[$key] = $g
        $created.Add($g)
    }
    # an array, not the List: PS 5.1 throws "Argument types do not match" on @() over a List[object]
    return ,($created.ToArray())
}

function Format-EventGroup($G) {
    $what = $G.Text
    if ($G.Hex) { $m = Get-HexMeaning $G.Hex; $what = $G.Hex + $(if ($m) { " ($m)" } else { '' }) }
    $when = if ($G.Count -gt 1) {
        " x $($G.Count.ToString('N0', [Globalization.CultureInfo]::InvariantCulture)) between $($G.First.ToString('HH:mm')) and $($G.Last.ToString('HH:mm'))"
    } else { " at $($G.First.ToString('HH:mm'))" }
    return "Event $($G.Id) $what$when, source $($G.Provider)"
}

# Phase 2 starts once components arrive and none failed, if every expected one is in or Setup is still alive.
function Get-MonitorPhase([int]$Components, [int]$Expected, [int]$Failed, [bool]$SetupAlive) {
    if ($Failed -eq 0 -and $Components -gt 0 -and (($Expected -gt 0 -and $Components -ge $Expected) -or $SetupAlive)) { return 'finishing' }
    return 'installing'
}
function Test-Stalled([string]$Phase, [double]$MinutesSinceProgress, [int]$StallMinutes) {
    return $Phase -eq 'installing' -and $MinutesSinceProgress -ge $StallMinutes
}
# Setup/msiexec burning CPU counts as progress; an idle wait loop uses far less than a second per poll.
function Test-CpuProgress($Previous, $Current, [double]$MinSeconds = 1) {
    return ($null -ne $Previous -and $null -ne $Current -and ($Current - $Previous) -ge $MinSeconds)
}

# Setup.exe has the last word: 0/3010/1641 with no failed component is a success, even at the time limit.
# A component that failed and later installed OK (e.g. retried after 1618) is not a failure.
function Get-InstallVerdict($Components, $SetupRc, [bool]$TimedOut, [string]$StopReason, $Failures,
                            [bool]$SetupStillRunning = $false, [int]$LimitMinutes = 0, [int]$Expected = 0) {
    $okList = @(0, 3010, 1641)
    # foreach, not @(): the live caller passes List[object], which @() rejects on PS 5.1
    $comps = @(foreach ($x in $Components) { $x })
    $bad = @()
    for ($ci = 0; $ci -lt $comps.Count; $ci++) {
        $c = $comps[$ci]
        if ($c.Ok) { continue }
        $later = @($comps | Select-Object -Skip ($ci + 1) | Where-Object { $_.Name -eq $c.Name -and $_.Ok })
        if ($later.Count -eq 0) { $bad += $c }
    }
    $setupOk = ($null -ne $SetupRc -and ($okList -contains $SetupRc))
    $rescued = $TimedOut -and $setupOk -and $bad.Count -eq 0
    if ($rescued) { $TimedOut = $false; $StopReason = "Setup.exe finished OK ($SetupRc) as the time limit was reached" }
    $okN = @($comps | Where-Object { $_.Ok } | ForEach-Object { $_.Name } | Select-Object -Unique).Count
    $reboot = ($SetupRc -eq 3010 -or $SetupRc -eq 1641)
    $fails = @(foreach ($x in $Failures) { $x })
    $warnFailures = $false
    if ($bad.Count -gt 0) {
        # a component that really failed beats a timeout: it is the more useful reason
        $result = "INSTALL FAILED - $($bad.Count) component(s)"; $rc = 1; $status = 'Failed'
        $reason = (@($bad | ForEach-Object { "$($_.Name): $(Explain $_.Code)" }) -join '; ')
    } elseif ($TimedOut -and $SetupStillRunning -and $null -eq $SetupRc -and $okN -gt 0 -and $fails.Count -eq 0 -and ($Expected -le 0 -or $okN -ge $Expected)) {
        # Every component is in; Setup.exe is only finishing. Report it, and let nothing destructive run next.
        $result = 'INSTALLED - SETUP STILL FINISHING'; $rc = 5; $status = 'InstalledSetupStillRunning'
        $reason = "$okN/$([math]::Max($okN, $Expected)) installed, Setup still finishing at $LimitMinutes min"
    } elseif ($TimedOut) {
        $result = 'TIMED OUT'; $rc = 2; $status = 'TimedOut'; $reason = $StopReason
    } elseif ($setupOk) {
        # Setup.exe succeeded and no component failed: other messages are warnings
        $result = $(if ($reboot) { 'SUCCESS - REBOOT REQUIRED' } else { 'SUCCESS' }); $rc = $(if ($reboot) { 3010 } else { 0 })
        $status = $(if ($reboot) { 'SuccessReboot' } else { 'Success' })
        $reason = $(if ($reboot) { "Setup.exe returned $(Explain $SetupRc)" } else { 'Setup.exe returned 0' })
        if ($rescued) { $reason += ' - the watcher time limit was reached, but Setup.exe had finished' }
        $warnFailures = $true
    } elseif ($fails.Count -gt 0) {
        $result = 'INSTALL FAILED'; $rc = 1; $status = 'Failed'; $reason = $fails[0]
    } elseif ($okN -gt 0) {
        $result = 'SUCCESS'; $rc = 0; $status = 'Success'; $reason = 'all components installed (no Setup.exe return value found)'
    } else {
        $result = 'INSTALL FAILED'; $rc = 1; $status = 'Failed'; $reason = 'no component results and no Setup.exe return value found'
    }
    return [pscustomobject]@{
        Status = $status; Rc = $rc; Result = $result; Reason = $reason; BadComps = $bad; OkCount = $okN
        Total = $okN + $bad.Count; Reboot = $reboot; SetupOk = $setupOk; TimedOut = $TimedOut; StopReason = $StopReason
        Rescued = $rescued; FailuresAreWarnings = $warnFailures
    }
}

# ------------------------------------------------------------------
# State
# ------------------------------------------------------------------
$script:readers    = @{}                                             # path -> reader state
$script:sessions   = @{}                                             # MSI path -> session state
$script:components = New-Object System.Collections.Generic.List[object]
$script:phases     = [ordered]@{}                                    # key -> @{ Name; Time; State; Label }
$script:cfgSteps   = New-Object System.Collections.Generic.List[string]
$script:warnList   = New-Object System.Collections.Generic.List[object]
$script:failures   = New-Object System.Collections.Generic.List[string]
$script:failLines  = New-Object System.Collections.Generic.List[string]
$script:failedMsi  = New-Object System.Collections.Generic.List[string]
$script:seenEvents = New-Object 'System.Collections.Generic.HashSet[long]'
$script:evtGroups  = [ordered]@{}
$script:knownFailures = Read-KnownFailures $KnownFailuresFile
$script:lastCpu    = $null
$script:phase      = 'installing'
# Events older than Setup.exe belong to whatever ran before it (warmgr, 5 Dec: 410 such lines).
$launch = @(Get-Process -Name 'Setup' -ErrorAction SilentlyContinue | ForEach-Object { try { $_.StartTime } catch { } } | Sort-Object)
$script:eventsSince = if ($launch.Count -gt 0) { $launch[0] } else { $startTime.AddMinutes(-3) }
$script:setupRc    = $null
$script:evtErrors  = 0
$script:evtReadable = $false
$script:ilogPath   = $null
$script:collectEvidence = $true   # turned off once monitoring ends (summary lines are not evidence)

# ------------------------------------------------------------------
# Output
# ------------------------------------------------------------------
function Log {
    param([string]$Message, [string]$Level = "INFO", $Time = $null)
    $ts = if ($Time) { $Time.ToString('hh\:mm\:ss') } else { (Get-Date).ToString('HH:mm:ss') }
    if ($Level -eq 'FAIL' -and $script:collectEvidence) {
        $kn = Get-Known $Message
        if ($kn) { Add-KnownSeen $ts $Message $kn; $Level = 'WARN'; $Message = "$Message  [known message: $kn]" }
    }
    $prefix = switch ($Level) { "OK" { "[PASS]" } "FAIL" { "[FAIL]" } "WARN" { "[WARN]" } "MSI" { "[MSI ]" } "CFG" { "[CFG ]" } "EVT" { "[EVT ]" } default { "[INFO]" } }
    $color  = switch ($Level) { "OK" { "Green" } "FAIL" { "Red" } "WARN" { "Yellow" } "MSI" { "Cyan" } "CFG" { "Magenta" } "EVT" { "DarkCyan" } default { "White" } }
    $line = "[$ts] $prefix $Message"
    Write-Host $line -ForegroundColor $color
    Add-Content -Path $monitorLog -Value $line -ErrorAction SilentlyContinue
    if ($Level -eq 'FAIL' -and $script:collectEvidence) { $script:failLines.Add("$ts  $Message") }
}
function Write-Out([string]$Line, [string]$Color = 'Gray') {
    Write-Host $Line -ForegroundColor $Color
    Add-Content -Path $monitorLog -Value $Line -ErrorAction SilentlyContinue
}
function Add-Failure([string]$What) {
    if (Get-Known $What) { return }      # known harmless message - never a failure
    if (-not $script:failures.Contains($What)) { $script:failures.Add($What) }
}
$script:lastProgress = Get-Date
$script:lastCompText = 'none yet'
function Now-T { return (Get-Date).TimeOfDay }
function Fmt-Short($span) {
    if ($null -eq $span) { return '-' }
    if ($span.TotalSeconds -lt 0) { return '-' }
    if ($span.TotalSeconds -lt 1) { return '<1s' }
    if ($span.TotalSeconds -lt 60) { return ('{0}s' -f [int][math]::Floor($span.TotalSeconds)) }
    if ($span.TotalHours -lt 1) { return ('{0}m {1:D2}s' -f [int][math]::Floor($span.TotalMinutes), $span.Seconds) }
    return ('{0}h {1:D2}m' -f [int][math]::Floor($span.TotalHours), $span.Minutes)
}
function Set-Phase([string]$Key, [string]$Name, $Time, [string]$State, [string]$Label) {
    $script:phases[$Key] = @{ Name = $Name; Time = $Time; State = $State; Label = $Label }
}

# ------------------------------------------------------------------
# Log discovery: all matching files written during this run
# ------------------------------------------------------------------
function Find-Logs([string]$Pattern) {
    $dirs = @()
    $dirs += @(Get-ChildItem -Path $InstallRoot -Directory -Filter "{*}" -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName })
    $dirs += $InstallRoot
    foreach ($alt in @($env:TEMP, "C:\Windows\Temp", "C:\ProgramData\ArchestrA\InstallLogs")) { if ($alt) { $dirs += $alt } }
    $files = foreach ($d in ($dirs | Select-Object -Unique)) {
        if (Test-Path $d) { Get-ChildItem -Path $d -Filter $Pattern -File -ErrorAction SilentlyContinue | Where-Object { $_.LastWriteTime -ge $since } }
    }
    return @($files | Sort-Object LastWriteTime)
}

# Incremental reader: only complete new lines since the last call, shared read.
function Read-NewLines($File, $DefaultEnc) {
    $key = $File.FullName
    if (-not $script:readers.ContainsKey($key)) { $script:readers[$key] = @{ Pos = 0; Rem = ''; Enc = $DefaultEnc } }
    $st = $script:readers[$key]
    $buf = $null; $read = 0
    try {
        $fs = [IO.File]::Open($key, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete)
    } catch { return @() }
    try {
        $len = $fs.Length
        if ($len -lt $st.Pos) { $st.Pos = 0; $st.Rem = '' }
        if ($len -le $st.Pos) { return @() }
        $count = [int]($len - $st.Pos)
        $buf = New-Object byte[] $count
        $fs.Position = $st.Pos
        while ($read -lt $count) { $n = $fs.Read($buf, $read, $count - $read); if ($n -le 0) { break }; $read += $n }
    } finally { $fs.Close() }
    $offset = 0
    if ($st.Pos -eq 0 -and $read -ge 2) {
        if ($buf[0] -eq 0xFF -and $buf[1] -eq 0xFE) { $st.Enc = [Text.Encoding]::Unicode; $offset = 2 }
        elseif ($read -ge 3 -and $buf[0] -eq 0xEF -and $buf[1] -eq 0xBB -and $buf[2] -eq 0xBF) { $st.Enc = [Text.Encoding]::UTF8; $offset = 3 }
    }
    $use = $read - $offset
    if ($st.Enc -eq [Text.Encoding]::Unicode -and ($use % 2) -eq 1) { $use-- }
    if ($use -le 0) { return @() }
    $text = $st.Rem + $st.Enc.GetString($buf, $offset, $use)
    $st.Pos += ($offset + $use)
    $parts = $text -split "`r?`n"
    $script:lastProgress = Get-Date       # the log is still growing
    $st.Rem = $parts[$parts.Count - 1]
    if ($parts.Count -le 1) { return @() }
    return $parts[0..($parts.Count - 2)]
}

# ------------------------------------------------------------------
# ILog
# ------------------------------------------------------------------
function Get-LineTime([string]$Line) {
    if ($Line -match '^\W{0,3}(\d{1,2}):(\d{2}):(\d{2})') { return (New-Object TimeSpan ([int]$Matches[1]), ([int]$Matches[2]), ([int]$Matches[3])) }
    return (Now-T)
}

function Parse-ILogLine([string]$line) {
    if ($line -match "Static Prerequisite.*required to install") {
        $t = Get-LineTime $line
        if (-not $script:phases.Contains('static')) { Set-Phase 'static' 'Static prerequisites' $t 'info' 'RUNNING'; Log "Static prerequisites installation starting..." "MSI" $t }
    }
    elseif ($line -match "Static Prerequisite Installation Completed") {
        $t = Get-LineTime $line
        $st = if ($script:phases.Contains('static')) { $script:phases['static'].Time } else { $t }
        Set-Phase 'static' 'Static prerequisites' $st 'ok' 'PASS'; $script:phases['static'].End = $t
        Log "Static prerequisites installed" "OK" $t
    }
    elseif ($line -match "Dynamic Prerequisite.*required to install") {
        $t = Get-LineTime $line
        if (-not $script:phases.Contains('dynamic')) { Set-Phase 'dynamic' 'Dynamic prerequisites' $t 'info' 'RUNNING'; Log "Dynamic prerequisites installation starting..." "MSI" $t }
    }
    elseif ($line -match "Dynamic Prerequisite Installation Completed") {
        $t = Get-LineTime $line
        $st = if ($script:phases.Contains('dynamic')) { $script:phases['dynamic'].Time } else { $t }
        Set-Phase 'dynamic' 'Dynamic prerequisites' $st 'ok' 'PASS'; $script:phases['dynamic'].End = $t
        Log "Dynamic prerequisites installed" "OK" $t
    }
    elseif ($line -match "WaitForFinish.*Configurator") {
        $t = Get-LineTime $line
        if (-not $script:phases.Contains('components')) { Set-Phase 'components' 'Component installs (Configurator launched)' $t 'info' 'RUNNING' }
        Log "Configurator launched - individual MSI installs now running..." "MSI" $t
    }
    elseif ($line -match "AfterInstall preparing.*feature[=]`"(.+?)`"" -or $line -match "AfterInstall preparing.*feature[=](.+?)\s+/") {
        $feature = $Matches[1].Trim().Trim('"')
        if (-not $script:cfgSteps.Contains($feature)) { $script:cfgSteps.Add($feature) }
        Log "Post-install config: $feature" "CFG" (Get-LineTime $line)
    }
    elseif ($line -match "the return value is (-?\d+)") {
        $t = Get-LineTime $line
        $code = [int]$Matches[1]
        $script:setupRc = $code
        if ($okCodes -contains $code) {
            Set-Phase 'final' 'Setup.exe final return code' $t 'ok' "$code"
            Log ("Setup.exe final return code: {0} (SUCCESS{1})" -f $code, $(if ($code -ne 0) { ' - reboot required' } else { '' })) "OK" $t
        } else {
            Set-Phase 'final' 'Setup.exe final return code' $t 'fail' "$code"
            Log "Setup.exe final return code: $(Explain $code) - FAILURE" "FAIL" $t
            Add-Failure "Setup.exe returned $(Explain $code)"
        }
    }
    elseif ($line -match "Error:(.+)" -and $line -notmatch "Error 87 getting VersionString") {
        $errMsg = $Matches[1].Trim()
        if ($errMsg.Length -gt 5) {
            $t = Get-LineTime $line
            if ($errMsg.Length -gt 200) { $errMsg = $errMsg.Substring(0, 200) + '...' }
            $kn = Get-Known $errMsg
            if ($kn) { Log "ILog message: $errMsg  [known message: $kn]" "WARN" $t; Add-KnownSeen $t.ToString('hh\:mm\:ss') "ILog: $errMsg" $kn }
            else { Log "ILog error: $errMsg" "WARN" $t; $script:warnList.Add(@{ T = $t; Text = "ILog: $errMsg" }) }
        }
    }
}

# ------------------------------------------------------------------
# MSI logs - one session per "=== Verbose logging started"
# ------------------------------------------------------------------
function New-Session { return @{ Start = $null; LastT = $null; Finalize = $null; Recorded = $false; Prop = ''; Evidence = (New-Object System.Collections.Generic.List[string]); Ring = (New-Object System.Collections.Generic.Queue[string]); Ctx = $false } }

function Add-Component($Name, $Ok, $Code, $Time, $Start, $Sub, $Evidence) {
    $took = if ($Start -and $Time) { $Time - $Start } else { $null }
    $script:components.Add(@{ Name = $Name; Ok = $Ok; Code = $Code; Finished = $Time; Took = $took; Sub = $Sub })
    $script:lastProgress = Get-Date
    $script:lastCompText = "$Name at $(if ($Time) { $Time.ToString('hh\:mm') } else { (Get-Date).ToString('HH:mm') })"
    if ($Ok) {
        Log ("[{0:D2}] {1} ({2})" -f $script:components.Count, $Name, (Fmt-Short $took)) "OK" $Time
    } else {
        Log ("[{0:D2}] {1} FAILED - result {2}" -f $script:components.Count, $Name, (Explain $Code)) "FAIL" $Time
        Add-Failure "Component $Name failed - result $(Explain $Code)"
        foreach ($e in $Evidence) { $script:failLines.Add($e) }
    }
}

function Parse-MsiLine([string]$Path, [string]$line) {
    if (-not $script:sessions.ContainsKey($Path)) { $script:sessions[$Path] = New-Session }
    $s = $script:sessions[$Path]
    if ($line.StartsWith('=== Verbose logging started')) { $script:sessions[$Path] = New-Session; return }
    # last 6 lines, so a real error can be shown with the lines around it
    $rl = $line.Trim(); if ($rl.Length -gt 200) { $rl = $rl.Substring(0, 200) + '...' }
    if ($rl) { $s.Ring.Enqueue($rl); while ($s.Ring.Count -gt 6) { [void]$s.Ring.Dequeue() } }
    # cheap pre-filter: MSI logs are huge
    $interesting = $line.Contains('Windows Installer') -or $line.Contains('Return value') -or $line.Contains('Property(S): ProductName') -or
                   $line.Contains('=== Logging stopped') -or $line.Contains('error code') -or $line.Contains('Product:')
    if ($line -match '\[(\d{2}):(\d{2}):(\d{2}):(\d{3})\]') {
        $t = New-Object TimeSpan 0, ([int]$Matches[1]), ([int]$Matches[2]), ([int]$Matches[3]), ([int]$Matches[4])
        if (-not $s.Start) { $s.Start = $t }
        $s.LastT = $t
    }
    if (-not $interesting) { return }
    $t = if ($s.LastT) { $s.LastT } else { Now-T }
    $leaf = Split-Path $Path -Leaf

    if ($line -match 'Windows Installer (installed the product|installed an update|removed the product|removed an update)\. Product Name: (.+?)\. Product Version: .*?status: (-?\d+)') {
        $name = $Matches[2].Trim(); $st = [int]$Matches[3]
        $ok = $okCodes -contains $st
        if (-not $ok) { $s.Evidence.Add("$($t.ToString('hh\:mm\:ss'))  [MSI]  $name - installation status $st  ($leaf)") }
        Add-Component $name $ok $st $t $s.Start $leaf $s.Evidence
        if (-not $ok) { $script:failedMsi.Add($Path) }
        $s.Recorded = $true
    }
    elseif ($line -match 'Property\(S\): ProductName = (.+)$') { $s.Prop = $Matches[1].Trim() }
    elseif ($line -match 'Action ended [\d:]+: InstallFinalize\. Return value (\d+)') { $s.Finalize = [int]$Matches[1] }
    elseif ($line -match 'Action ended [\d:]+: (\w+)\. Return value 3\.') {
        if ($s.Evidence.Count -lt 6) { $s.Evidence.Add("$($t.ToString('hh\:mm\:ss'))  [MSI]  Action $($Matches[1]) failed (Return value 3)  ($leaf)") }
        if (-not $s.Ctx) {
            $s.Ctx = $true
            $s.Evidence.Add("      lines before it in ${leaf}:")
            foreach ($cl in $s.Ring.ToArray()) { $s.Evidence.Add("        $cl") }
        }
    }
    elseif ($line -match '(?i)returned actual error code (\d+)' -or $line -match '(?i)\bError (\d{4})\.') {
        $msg = $line.Trim(); if ($msg.Length -gt 180) { $msg = $msg.Substring(0, 180) + '...' }
        if (Get-Known $msg) { return }
        if (-not $s.Ctx -and $line -match '(?i)returned actual error code') {
            $s.Ctx = $true
            $s.Evidence.Add("      lines before it in ${leaf}:")
            foreach ($cl in @($s.Ring.ToArray() | Select-Object -SkipLast 1)) { $s.Evidence.Add("        $cl") }
        }
        if ($s.Evidence.Count -lt 12) { $s.Evidence.Add("$($t.ToString('hh\:mm\:ss'))  [MSI]  $msg") }
    }
    elseif ($line -match 'Product: (.+?) -- (.*)$' -and ($pn = $Matches[1].Trim()) -and ($pm = $Matches[2].Trim()) -and $pm -match '(?i)fail') {
        $s.Evidence.Add("$($t.ToString('hh\:mm\:ss'))  [MSI]  Product: $pn -- $pm")
    }
    elseif ($line.Contains('=== Logging stopped')) {
        # Fallback when no "Windows Installer installed ..." line was written
        if (-not $s.Recorded -and $null -ne $s.Finalize) {
            $name = if ($s.Prop) { $s.Prop } else { [IO.Path]::GetFileNameWithoutExtension($leaf) }
            $ok = ($s.Finalize -eq 1)
            if (-not $ok) { $script:failedMsi.Add($Path) }
            Add-Component $name $ok $s.Finalize $t $s.Start $leaf $s.Evidence
            $s.Recorded = $true
        }
    }
}

# ------------------------------------------------------------------
# Event Viewer
# ------------------------------------------------------------------
function Poll-EventViewer {
    try {
        $events = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'MsiInstaller'; StartTime = $script:eventsSince } -ErrorAction Stop
        $script:evtReadable = $true
    } catch {
        if ($_.FullyQualifiedErrorId -like 'NoMatchingEventsFound*') { $script:evtReadable = $true }
        return
    }
    $fresh = @($events | Where-Object { $script:seenEvents.Add([long]$_.RecordId) })
    if ($fresh.Count -eq 0) { return }
    $script:lastProgress = Get-Date      # a new event is progress
    foreach ($evt in ($fresh | Where-Object { Test-EventSuccess $_ } | Sort-Object RecordId)) {
        $msg = [string]$evt.Message
        $product = ''
        if ($msg -match 'Product Name: (.+?)\. Product Version') { $product = $Matches[1].Trim() }
        elseif ($msg -match 'Product:\s*(.+?)\s*--') { $product = $Matches[1].Trim() }
        if ($product -and -not (@($script:components | Where-Object { $_.Name -eq $product }).Count)) {
            Log "[EventLog] $product - installed successfully" "EVT" $evt.TimeCreated.TimeOfDay
        }
    }
    foreach ($g in (Group-InstallEvents $fresh $script:eventsSince $script:evtGroups $script:knownFailures)) {
        $line = "Event $($g.Id): $($g.Text) (source $($g.Provider); repeats are counted)"
        if ($g.IsFailure) {
            $script:evtErrors++
            Log $line "FAIL" $g.First.TimeOfDay
            Add-Failure "Event $($g.Id): $($g.Text)"
        } else {
            Log $line "WARN" $g.First.TimeOfDay
        }
    }
}

function Poll-All {
    $ilogs = Find-Logs "ILog*.log"
    if ($ilogs.Count -gt 0) {
        $newest = $ilogs[-1]
        if ($script:ilogPath -and $newest.FullName -ne $script:ilogPath) { Log "Switched to newer ILog: $($newest.Name)" }
        $script:ilogPath = $newest.FullName
        foreach ($l in (Read-NewLines $newest ([Text.Encoding]::UTF8))) { Parse-ILogLine $l }
    }
    foreach ($m in (Find-Logs "MSI*.log")) {
        foreach ($l in (Read-NewLines $m ([Text.Encoding]::Unicode))) { Parse-MsiLine $m.FullName $l }
    }
    Poll-EventViewer
}

# ==================================================================
# MAIN LOOP
# ==================================================================
Write-Out "==========================================================" 'Cyan'
Log "SILENT INSTALL MONITOR STARTED"
Log "Install root: $InstallRoot"
Log "Poll interval: ${PollSeconds}s | Time limit: ${TimeoutMinutes}m total, ${StallMinutes}m without progress while components install"
Log "Events read from: $($script:eventsSince.ToString('HH:mm:ss')) (Setup.exe start)"
Log "Known messages: $($script:known.Count) ($(if (Test-Path -LiteralPath $KnownMessagesFile) { $KnownMessagesFile } else { 'built-in list' }))"
Log "Monitor log: $monitorLog"
Write-Out "==========================================================" 'Cyan'

$timedOut = $false
$stopReason = ''
$pollCount = 0
$lastStatus = Get-Date
$idleSince = $null
$procNames = @("Setup", "FormLoader", "Configurator", "msiexec")

while ($true) {
    $pollCount++
    Poll-All

    if (((Get-Date) - $lastStatus).TotalSeconds -ge 60) {
        $elapsed = Fmt-Short ((Get-Date) - $startTime)
        $okN = @($script:components | Where-Object { $_.Ok }).Count
        $badN = $script:components.Count - $okN
        $procs = Get-Process -Name $procNames -ErrorAction SilentlyContinue
        $pn = if ($procs) { ($procs | Select-Object -ExpandProperty ProcessName -Unique) -join ", " } else { 'none' }
        Log "Active: $pn | Components: $($script:components.Count) ($okN ok, $badN fail) | Elapsed: $elapsed"
        $lastStatus = Get-Date
    }

    # Finished when Setup/FormLoader/Configurator are gone and either the
    # final return value was seen, or components were installed and the
    # Windows Installer has also gone quiet.
    $setupSide = Get-Process -Name "Setup", "FormLoader", "Configurator" -ErrorAction SilentlyContinue
    $msiRunning = Get-Process -Name "msiexec" -ErrorAction SilentlyContinue
    if (-not $setupSide -and $pollCount -gt 3) {
        if ($null -ne $script:setupRc) { break }
        if ($script:components.Count -gt 0 -and -not $msiRunning) { break }
        if ($script:components.Count -gt 0) {
            if (-not $idleSince) { $idleSince = Get-Date }
            elseif (((Get-Date) - $idleSince).TotalMinutes -ge 3) { break }   # msiexec service can linger
        }
    } else { $idleSince = $null }

    if ((Get-Date) -ge $deadline) {
        $timedOut = $true
        $stopReason = "Time limit of $TimeoutMinutes min reached; last component: $($script:lastCompText)"
        break
    }

    $cpu = $null
    $cpuProcs = @(Get-Process -Name 'Setup', 'msiexec' -ErrorAction SilentlyContinue)
    if ($cpuProcs.Count -gt 0) { $cpu = [double](($cpuProcs | Measure-Object -Property CPU -Sum).Sum) }
    if (Test-CpuProgress $script:lastCpu $cpu) { $script:lastProgress = Get-Date }
    $script:lastCpu = $cpu

    $failedN = @($script:components | Where-Object { -not $_.Ok }).Count
    $alive = [bool](Get-Process -Name 'Setup', 'FormLoader' -ErrorAction SilentlyContinue)
    $phase = Get-MonitorPhase $script:components.Count $ExpectedComponents $failedN $alive
    if ($phase -ne $script:phase) {
        $script:phase = $phase
        if ($phase -eq 'finishing') { Log "Phase 2 - finishing: $($script:components.Count) component(s) in; waiting for Setup.exe to exit (no-progress rule off, total limit $TimeoutMinutes min)" }
        else { Log "Phase 1 - installing components (no-progress limit $StallMinutes min)" }
    }
    if (Test-Stalled $phase ((Get-Date) - $script:lastProgress).TotalMinutes $StallMinutes) {
        $timedOut = $true
        $stopReason = "No progress for $StallMinutes min; last component: $($script:lastCompText)"
        break
    }
    Start-Sleep -Seconds $PollSeconds
}

Start-Sleep -Seconds 3
Poll-All      # catch the final log lines
if ($timedOut -and $null -eq $script:setupRc) {
    # Setup.exe may be just finishing - give it one more minute to write its result
    $graceEnd = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $graceEnd -and $null -eq $script:setupRc) { Start-Sleep -Seconds 10; Poll-All }
}
$end = Get-Date
$script:collectEvidence = $false
if ($timedOut) { Log $stopReason "WARN" }

foreach ($g in $script:evtGroups.Values) {
    $line = Format-EventGroup $g
    Log $line $(if ($g.IsFailure) { 'FAIL' } else { 'WARN' })
    if ($g.IsFailure) { $script:failLines.Add($line) } else { $script:warnList.Add(@{ T = $g.First.TimeOfDay; Text = $line }) }
}

$stillRunning = $timedOut -and [bool](Get-Process -Name 'Setup', 'FormLoader' -ErrorAction SilentlyContinue)
$v = Get-InstallVerdict $script:components $script:setupRc $timedOut $stopReason $script:failures $stillRunning $TimeoutMinutes $ExpectedComponents
if ($v.Rescued) {
    Log "Setup.exe returned $(Explain $script:setupRc) - install counted as successful (the time limit was reached, but Setup finished OK)" "OK"
}
$timedOut = $v.TimedOut; $stopReason = $v.StopReason
$badComps = $v.BadComps; $setupOk = $v.SetupOk

# ------------------------------------------------------------------
# Result
# ------------------------------------------------------------------
$badN = $badComps.Count
$okN  = $v.OkCount
$compTotal = $v.Total
$reboot = $v.Reboot
$result = $v.Result; $rc = $v.Rc; $status = $v.Status; $reason = $v.Reason
if ($v.FailuresAreWarnings) {
    foreach ($f in $script:failures) { $script:warnList.Add(@{ T = (Now-T); Text = "Setup succeeded; also seen: $f" }) }
    $script:failures.Clear()
}

# Component phase summary
if ($script:components.Count -gt 0) {
    $first = $script:components[0]; $last = $script:components[$script:components.Count - 1]
    $firstStart = if ($script:phases.Contains('components')) { $script:phases['components'].Time } elseif ($first.Took) { $first.Finished - $first.Took } else { $first.Finished }
    Set-Phase 'components' 'Component installs (Configurator launched)' $firstStart $(if ($badN -gt 0) { 'fail' } else { 'ok' }) $(if ($badN -gt 0) { "$badN FAILED" } else { "$okN OK" })
    $script:phases['components'].End = $last.Finished
}
if ($script:cfgSteps.Count -gt 0) { Set-Phase 'aftercfg' "Post-install configuration by Setup ($($script:cfgSteps.Count) features)" $null 'ok' 'DONE' }

# ------------------------------------------------------------------
# Console summary (same shape as before)
# ------------------------------------------------------------------
Write-Out ""
Write-Out "==========================================================" 'Cyan'
Log "INSTALL COMPLETE - $result" $(if ($rc -eq 0 -or $rc -eq 3010) { 'OK' } else { 'FAIL' })
Write-Out "==========================================================" 'Cyan'
Log "Total components: $compTotal"
Log "Successful: $okN" "OK"
if ($badN -gt 0) {
    Log "Failed: $badN" "FAIL"
    foreach ($c in $badComps) { Write-Out "    - $($c.Name): result $(Explain $c.Code)" 'Red' }
}
if ($script:knownSeen.Count -gt 0) {
    Write-Out "  Known messages (safe to ignore): $($script:knownSeen.Count)" 'DarkYellow'
    foreach ($k in $script:knownSeen) { Write-Out "    - $($k.Note)$(if ($k.Count -gt 1) { " (x$($k.Count))" })" 'DarkYellow' }
}
if ($null -ne $script:setupRc) { Log "Setup.exe return code: $($script:setupRc)" }
Log "Total elapsed time: $(Fmt-Short ($end - $startTime))"
if ($script:components.Count -gt 0) {
    Write-Out ""
    Log "INSTALLED COMPONENTS:" "OK"
    $i = 0
    foreach ($c in $script:components) {
        $i++
        Write-Out ("  [{0:D2}] {1}  {2,-8} {3}{4}" -f $i, $c.Finished.ToString('hh\:mm\:ss'), (Fmt-Short $c.Took), $c.Name, $(if ($c.Ok) { '' } else { "   <-- FAILED ($($c.Code))" })) $(if ($c.Ok) { 'DarkGreen' } else { 'Red' })
    }
}
Write-Out "==========================================================" 'Cyan'

# ------------------------------------------------------------------
# Copy logs for TestAgent: ILog always, MSI logs of failed products
# ------------------------------------------------------------------
$copyDir = Join-Path $LogDir "InstallLogs_$stamp"
$copied = 0
$toCopy = @()
if ($script:ilogPath) { $toCopy += $script:ilogPath }
$toCopy += @($script:failedMsi | Select-Object -Unique)
foreach ($f in $toCopy) {
    if (Test-Path -LiteralPath $f) {
        New-Item -ItemType Directory -Force -Path $copyDir -ErrorAction SilentlyContinue | Out-Null
        Copy-Item -LiteralPath $f -Destination $copyDir -Force -ErrorAction SilentlyContinue
        $copied++
    }
}

# ------------------------------------------------------------------
# Result file + HTML report
# ------------------------------------------------------------------
if (-not $ResultFile) { $ResultFile = Join-Path $LogDir "InstallResult_$stamp.json" }
$htmlFile = Join-Path (Split-Path $ResultFile) (([IO.Path]::GetFileNameWithoutExtension($ResultFile) -replace '^InstallResult', 'InstallReport') + '.html')
if ($htmlFile -eq $ResultFile) { $htmlFile = $ResultFile + '.html' }

$build = ''
if ($BuildPath) { $build = Split-Path ($BuildPath.TrimEnd('\')) -Leaf }
$product = 'AVEVA System Platform'

$items = @(foreach ($c in $script:components) {
    $isBad = (-not $c.Ok) -and ($badComps -contains $c)
    [pscustomobject]@{ name = $c.Name; sub = $c.Sub; state = $(if ($c.Ok) { 'ok' } elseif ($isBad) { 'fail' } else { 'warn' }); code = "$($c.Code)"; codeText = $(if ($codeText.ContainsKey("$($c.Code)")) { $codeText["$($c.Code)"] } else { '' })
                       finished = $c.Finished.ToString('hh\:mm\:ss'); took = (Fmt-Short $c.Took); reboot = $false }
})
$phaseRows = @()
$order = @('static', 'dynamic', 'components', 'aftercfg', 'final')
foreach ($k in $order) {
    if (-not $script:phases.Contains($k)) { continue }
    $p = $script:phases[$k]
    $tt = if ($p.Time) { $p.Time.ToString('hh\:mm\:ss') } else { '-' }
    if ($p.End -and $p.Time -and ($p.End -ne $p.Time)) { $tt = "$tt -> $($p.End.ToString('hh\:mm\:ss'))" }
    $phaseRows += [pscustomobject]@{ name = $p.Name; time = $tt; state = $p.State; label = $p.Label }
}
if ($timedOut) {
    $phaseRows += $(if ($status -eq 'InstalledSetupStillRunning') { [pscustomobject]@{ name = "Monitor - $reason"; time = $end.ToString('HH:mm:ss'); state = 'warn'; label = 'SETUP STILL FINISHING' } }
                    else { [pscustomobject]@{ name = "Monitor - $stopReason"; time = $end.ToString('HH:mm:ss'); state = 'fail'; label = 'TIMED OUT' } })
}

$checks = @(
    $(if ($null -eq $script:setupRc) { [pscustomobject]@{ name = 'Setup ILog'; text = 'no final return value found'; state = 'warn' } }
      else { [pscustomobject]@{ name = 'Setup ILog'; text = "Return value $($script:setupRc)"; state = $(if ($okCodes -contains $script:setupRc) { 'ok' } else { 'fail' }) } }),
    $(if ($script:components.Count -eq 0) { [pscustomobject]@{ name = 'Windows Installer logs'; text = 'no product results found'; state = 'warn' } }
      else { [pscustomobject]@{ name = 'Windows Installer logs'; text = "$okN of $compTotal products OK"; state = $(if ($badN -gt 0) { 'fail' } else { 'ok' }) } }),
    $(if (-not $script:evtReadable) { [pscustomobject]@{ name = 'Event Viewer'; text = 'not readable on this machine'; state = 'skip' } }
      else { [pscustomobject]@{ name = 'Event Viewer'; text = "$($script:evtErrors) known failure(s), $(@($script:evtGroups.Values | Where-Object { -not $_.IsFailure }).Count) other message(s) since Setup started"; state = $(if ($script:evtErrors -gt 0) { 'fail' } else { 'ok' }) } })
)

$details = @()
if ($script:failures.Count -gt 0 -or $timedOut) {
    $lines = @()
    if ($timedOut) { $lines += $(if ($status -eq 'InstalledSetupStillRunning') { "$reason - nothing else was run." } else { "$stopReason - the install may still be running." }) }
    $lines += @($script:failures | Select-Object -First 8)
    $ev = @($script:failLines | Select-Object -Unique | Select-Object -First 10)
    if ($ev.Count -gt 0) { $lines += ''; $lines += 'Evidence from the logs:'; $lines += $ev }
    if ($copied -gt 0) { $lines += ''; $lines += "Logs copied to: $copyDir" }
    $badNames = @($badComps | ForEach-Object { $_.Name })
    $title = if ($status -eq 'InstalledSetupStillRunning') { 'Installed; Setup.exe still finishing' } elseif ($timedOut) { $(if ($stopReason -like 'No progress*') { 'Install stopped making progress' } else { 'Install did not finish in time' }) } elseif ($badNames.Count -gt 0) { ($badNames -join ', ') + ' - installation failed' } else { "$($script:failures.Count) problem(s) found" }
    $details += [pscustomobject]@{ title = $title; lines = $lines }
}

$logs = @([pscustomobject]@{ name = 'Monitor timeline'; path = $monitorLog })
if ($BatchLog) { $logs += [pscustomobject]@{ name = 'Batch log'; path = $BatchLog } }
if ($copied -gt 0) { $logs += [pscustomobject]@{ name = 'Installer logs'; path = "$copyDir\  ($copied files)" } }
if ($script:ilogPath) { $logs += [pscustomobject]@{ name = 'Setup ILog (original)'; path = $script:ilogPath } }

$resultObj = [pscustomobject]@{
    type = 'install'; product = $product; machine = $env:COMPUTERNAME; build = $build
    dateText = $startTime.ToString('dd MMM yyyy', [Globalization.CultureInfo]::InvariantCulture)
    startedText = $startTime.ToString('dd MMM yyyy HH:mm:ss', [Globalization.CultureInfo]::InvariantCulture)
    finishedText = $end.ToString('dd MMM yyyy HH:mm:ss', [Globalization.CultureInfo]::InvariantCulture)
    duration = (Fmt-Short ($end - $startTime))
    durationHms = ('{0:D2}:{1:D2}:{2:D2}' -f [int][math]::Floor(($end - $startTime).TotalHours), ($end - $startTime).Minutes, ($end - $startTime).Seconds)
    status = $status; reason = $reason; stopReason = $stopReason
    componentsOk = $okN; componentsTotal = $compTotal
    setupCodeText = $(if ($null -ne $script:setupRc) { Explain $script:setupRc } else { '' })
    knownWarnings = @(foreach ($k in $script:knownSeen) { [pscustomobject]@{ time = "$($k.T)"; text = $k.Text; note = $k.Note; count = $k.Count } })
    result = $result; exitCode = "$rc"; setupExitCode = $(if ($null -ne $script:setupRc) { "$($script:setupRc)" } else { '' })
    reboot = [bool]$reboot; rebootCount = 0
    items = $items; notApplicable = @(); steps = @(); phases = $phaseRows
    checks = $checks; failureDetails = $details
    warnings = @(foreach ($w in $script:warnList) { [pscustomobject]@{ time = $w.T.ToString('hh\:mm\:ss'); text = $w.Text } })
    logs = $logs; htmlFile = $htmlFile; responseFile = $ResponseFile
    generatedBy = 'Monitor-SilentInstall.ps1'
    sources = 'Setup ILog, MSI logs and MsiInstaller events (since Setup.exe started) in Event Viewer'
    legend = 'Exit codes: <b>0</b> success &middot; <b>10</b> success, restart needed (only with /exit10) &middot; <b>1</b> install failed &middot; <b>2</b> timed out, may still be running &middot; <b>3</b> something missing (build path, Setup.exe or response file) &middot; <b>4</b> Configurator failed &middot; <b>5</b> installed, Setup.exe still finishing'
}
try {
    $resultObj | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $ResultFile -Encoding UTF8
    $renderer = Join-Path $PSScriptRoot 'New-InstallReport.ps1'
    if (Test-Path $renderer) { & $renderer -ResultJson $ResultFile }
    else { Log "New-InstallReport.ps1 not found next to this script - HTML report not created" "WARN" }
} catch {
    Log "Could not write the report: $($_.Exception.Message)" "WARN"
}

exit $rc
