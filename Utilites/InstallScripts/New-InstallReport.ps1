<#
.SYNOPSIS
    Builds the email-ready HTML report for a silent install or patch from
    the result JSON written by Monitor-SilentInstall.ps1 /
    Monitor-PatchInstall.ps1.

.DESCRIPTION
    Called twice:
      1. by the monitor at the end of the install/patch
      2. by the batch file after the Configurator, to add its result
         (-ConfiguratorStatus ...) and the final exit code
    Each call updates the JSON and rewrites the same HTML file, plus a
    copy named <Type>Report_Latest.html so a controller can always pick up
    the newest report from a fixed name.

    The HTML uses tables and inline styles only (no scripts, no external
    files), so it can be sent as an email body (Outlook-safe).

.EXAMPLE
    .\New-InstallReport.ps1 -ResultJson C:\InstallLogs\PatchResult_20261119_073020.json

.EXAMPLE
    .\New-InstallReport.ps1 -ResultJson C:\InstallLogs\PatchResult_20261119_073020.json `
        -ConfiguratorStatus Pass -ConfiguratorExit 0 -ConfiguratorStart 07:44:12 -ConfiguratorEnd 07:51:40 `
        -ConfiguratorResponse C:\TestSetup\SP2023R2SP2\ResponseFiles\response_JVGR2.txt -FinalExitCode 3010
#>
param(
    [Parameter(Mandatory = $true)] [string]$ResultJson,
    [ValidateSet('', 'Pass', 'Fail', 'Skipped')] [string]$ConfiguratorStatus = '',
    [string]$ConfiguratorExit,
    [string]$ConfiguratorStart,
    [string]$ConfiguratorEnd,
    [string]$ConfiguratorFeatures,
    [string]$ConfiguratorResponse,
    [string]$ConfiguratorNote,
    [string]$FinalExitCode,
    [switch]$PrintStatus,     # also print the per-component status table to the console
    [switch]$ResultLine,      # print the one-line RESULT summary as the very last line
    [string]$CopyTo           # folder (e.g. on the controller) to copy the report, JSON and logs to
)

# Batch files pass '-' for "no value" (Windows PowerShell 5.1 rejects an
# empty "" argument after -File), so treat '-' as empty.
function Clean([string]$v) { if ($v -eq '-') { return '' } return $v }

# The five status words the controller understands; the detail stays in the reason and exit code.
function Get-ResultStatus([string]$Status, [string]$ExitCode) {
    switch ($Status) {
        'Success'       { return 'Success' }
        'SuccessReboot' { return 'SuccessReboot' }
        'TimedOut'      { return 'TimedOut' }
        'InstalledSetupStillRunning' { return 'InstalledSetupStillRunning' }
        'Missing'       { return 'PrereqMissing' }
        'PrereqMissing' { return 'PrereqMissing' }
        ''              { break }
        default         { return 'Failed' }
    }
    switch ("$ExitCode") { '0' { 'Success' } '10' { 'SuccessReboot' } '3010' { 'SuccessReboot' } '2' { 'TimedOut' } '3' { 'PrereqMissing' } '5' { 'InstalledSetupStillRunning' } default { 'Failed' } }
}

function Format-ResultLine([string]$Status, [string]$Machine, [string]$Build, [string]$Ok, [string]$Total, [string]$Setup,
                           [string]$Configurator, [string]$Duration, [string]$ExitCode, [string]$Reason, [string]$Log) {
    function V([string]$s) { if ($s) { $s } else { '-' } }
    $rsn = ("$Reason" -replace '"', "'" -replace '[\r\n]+', ' ').Trim()
    return ('RESULT status={0} machine={1} build={2} components={3}/{4} setup={5} configurator={6} duration={7} exit={8} reason="{9}" log="{10}"' -f `
        (Get-ResultStatus $Status $ExitCode), (V "$Machine".ToLower()), (V $Build), (V $Ok), (V $Total), (V $Setup), (V $Configurator), (V $Duration), (V $ExitCode), $rsn, (V $Log))
}

# The RESULT line is the controller's only verdict, so print it even when this script fails.
trap {
    if ($ResultLine) {
        Write-Host (Format-ResultLine '' $env:COMPUTERNAME '' '?' '?' '' '' '' (Clean $FinalExitCode) "install report failed: $($_.Exception.Message)" '')
    }
    exit 1
}

$ConfiguratorExit     = Clean $ConfiguratorExit
$ConfiguratorStart    = Clean $ConfiguratorStart
$ConfiguratorEnd      = Clean $ConfiguratorEnd
$ConfiguratorFeatures = Clean $ConfiguratorFeatures
$ConfiguratorResponse = Clean $ConfiguratorResponse
$ConfiguratorNote     = Clean $ConfiguratorNote
$FinalExitCode        = Clean $FinalExitCode
$CopyTo               = Clean $CopyTo

if (-not (Test-Path -LiteralPath $ResultJson)) {
    Write-Host "[WARN] Report not created - result file not found: $ResultJson" -ForegroundColor Yellow
    if ($ResultLine) { Write-Host (Format-ResultLine '' $env:COMPUTERNAME '' '?' '?' '' $ConfiguratorStatus '' $FinalExitCode "no result file from the monitor: $ResultJson" '') }
    return
}
$r = Get-Content -Raw -LiteralPath $ResultJson | ConvertFrom-Json

# ------------------------------------------------------------------
# Merge configurator result / final exit code from the batch file
# ------------------------------------------------------------------
if ($ConfiguratorStatus) {
    $cfg = [pscustomobject]@{
        status       = $ConfiguratorStatus
        exitCode     = $ConfiguratorExit
        started      = $ConfiguratorStart
        finished     = $ConfiguratorEnd
        features     = $ConfiguratorFeatures
        responseFile = $ConfiguratorResponse
        note         = $ConfiguratorNote
    }
    $r | Add-Member -NotePropertyName configurator -NotePropertyValue $cfg -Force
    if ($ConfiguratorStatus -eq 'Fail') {
        $r.result = if ($r.type -eq 'patch') { 'PATCH INSTALLED - CONFIGURATOR FAILED' } else { 'INSTALLED - CONFIGURATOR FAILED' }
    }
}
if ($FinalExitCode -ne '') { $r.exitCode = $FinalExitCode }

# Status words used by the RESULT line, the banner and the controller:
# Success, SuccessReboot, Failed, TimedOut, NothingInstalled, ConfiguratorFailed
$monStatus = "$($r.status)"
if (-not $monStatus) {
    if ($r.result -like 'SUCCESS*') { $monStatus = $(if ($r.reboot) { 'SuccessReboot' } else { 'Success' }) }
    elseif ($r.result -like 'NOTHING*') { $monStatus = 'NothingInstalled' }
    elseif ($r.result -like 'TIMED*') { $monStatus = 'TimedOut' }
    else { $monStatus = 'Failed' }
}
$finalStatus = $monStatus
$finalReason = "$($r.reason)"
if ($r.configurator -and $r.configurator.status -eq 'Fail') {
    $finalStatus = 'ConfiguratorFailed'
    $finalReason = "Configurator exit code $($r.configurator.exitCode)" + $(if ($monStatus -eq 'SuccessReboot') { '; install itself OK, restart needed' } else { '; install itself OK' })
}
if (-not $finalReason) { $finalReason = "$($r.result)" }
$r | Add-Member -NotePropertyName finalStatus -NotePropertyValue $finalStatus -Force
$r | Add-Member -NotePropertyName finalReason -NotePropertyValue $finalReason -Force
$r | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $ResultJson -Encoding UTF8

# ------------------------------------------------------------------
# HTML helpers (email-safe)
# ------------------------------------------------------------------
$C = @{
    navy = '#1F3A5F'; ink = '#202124'; muted = '#5F6368'; line = '#E0E3E7'
    bg = '#F3F5F7'; card = '#FFFFFF'; zebra = '#FAFBFC'
    ok = '#137333'; ok_bg = '#E6F4EA'; fail = '#B3261E'; fail_bg = '#FCE8E6'
    warn = '#8A5A00'; warn_bg = '#FEF3D6'; info = '#1A5FB4'; info_bg = '#E8F0FE'
    skip = '#5F6368'; skip_bg = '#F1F3F4'
}
$FONT = 'Segoe UI, Arial, Helvetica, sans-serif'
$MONO = 'Consolas, Menlo, monospace'

function Enc($s) { return [System.Net.WebUtility]::HtmlEncode([string]$s) }
function Arr($x) { if ($null -eq $x) { return @() } return @($x) }

function Pill([string]$Text, [string]$Kind) {
    if ($Kind -eq 'fail') {
        return "<span style=""display:inline-block;padding:2px 9px;border-radius:10px;background:$($C.fail);color:#FFFFFF;font-weight:600;font-size:11px;letter-spacing:.3px;white-space:nowrap"">$(Enc $Text)</span>"
    }
    if (-not $C.ContainsKey($Kind)) { $Kind = 'skip' }
    return "<span style=""display:inline-block;padding:2px 9px;border-radius:10px;background:$($C[$Kind + '_bg']);color:$($C[$Kind]);font-weight:600;font-size:11px;letter-spacing:.3px;white-space:nowrap"">$(Enc $Text)</span>"
}
function Mono($s) { return "<span style=""font-family:$MONO"">$(Enc $s)</span>" }
function Muted($s) { return "<span style=""font-size:11.5px;color:$($C.muted);font-weight:400"">&nbsp;$(Enc $s)</span>" }

function Section([string]$Title, [string]$Inner, [string]$Note = '') {
    $n = if ($Note) { "<span style=""color:$($C.muted);font-weight:400""> &nbsp;$(Enc $Note)</span>" } else { '' }
    return @"
<tr><td style="padding:22px 28px 0 28px">
  <div style="font-size:13px;font-weight:700;color:$($C.navy);text-transform:uppercase;letter-spacing:.6px;padding-bottom:8px;border-bottom:2px solid $($C.navy)">$(Enc $Title)$n</div>
  $Inner
</td></tr>
"@
}

# $Rows: array of @{ cells = @(html...); bg = optional colour }
function Table($Headers, $Rows, $Widths, $Align) {
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.Append('<table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="border-collapse:collapse;margin-top:6px"><tr>')
    for ($i = 0; $i -lt $Headers.Count; $i++) {
        $w = if ($Widths -and $Widths[$i]) { "width:$($Widths[$i]);" } else { '' }
        $a = if ($Align) { $Align[$i] } else { 'left' }
        [void]$sb.Append("<th style=""${w}text-align:$a;padding:7px 8px;font-size:11px;color:$($C.muted);font-weight:600;text-transform:uppercase;letter-spacing:.4px;border-bottom:1px solid $($C.line)"">$(Enc $Headers[$i])</th>")
    }
    [void]$sb.Append('</tr>')
    $ri = 0
    foreach ($row in $Rows) {
        $bg = if ($row.bg) { $row.bg } elseif ($ri % 2) { $C.zebra } else { $C.card }
        [void]$sb.Append("<tr style=""background:$bg"">")
        $cells = @($row.cells)
        for ($i = 0; $i -lt $cells.Count; $i++) {
            $a = if ($Align) { $Align[$i] } else { 'left' }
            [void]$sb.Append("<td style=""text-align:$a;padding:7px 8px;font-size:12.5px;color:$($C.ink);border-bottom:1px solid $($C.line);vertical-align:top"">$($cells[$i])</td>")
        }
        [void]$sb.Append('</tr>')
        $ri++
    }
    [void]$sb.Append('</table>')
    return $sb.ToString()
}

# $Pairs: array of @(label, valueHtml), 3 per row
function KvGrid($Pairs) {
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.Append('<table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="border-collapse:collapse;margin-top:12px">')
    for ($i = 0; $i -lt $Pairs.Count; $i += 3) {
        [void]$sb.Append('<tr>')
        for ($j = $i; $j -lt $i + 3; $j++) {
            $label = ''; $value = ''
            if ($j -lt $Pairs.Count) { $label = $Pairs[$j][0]; $value = $Pairs[$j][1] }
            [void]$sb.Append("<td width=""33%"" style=""padding:10px 12px;border:1px solid $($C.line);background:$($C.card);vertical-align:top""><div style=""font-size:10.5px;color:$($C.muted);text-transform:uppercase;letter-spacing:.5px"">$(Enc $label)</div><div style=""font-size:14px;color:$($C.ink);font-weight:600;padding-top:3px"">$value</div></td>")
        }
        [void]$sb.Append('</tr>')
    }
    [void]$sb.Append('</table>')
    return $sb.ToString()
}

function CheckLine($Items) {
    $tds = ''
    foreach ($it in $Items) {
        $k = $it.state; if (-not $C.ContainsKey($k)) { $k = 'skip' }
        $tds += "<td style=""padding:9px 10px;border:1px solid $($C.line);background:$($C[$k + '_bg']);vertical-align:top""><div style=""font-size:10.5px;color:$($C.muted);text-transform:uppercase;letter-spacing:.5px"">$(Enc $it.name)</div><div style=""font-size:12.5px;color:$($C[$k]);font-weight:600;padding-top:2px"">$(Enc $it.text)</div></td>"
    }
    if (-not $tds) { return '' }
    return "<table role=""presentation"" width=""100%"" cellpadding=""0"" cellspacing=""0"" style=""border-collapse:collapse;margin-top:10px""><tr>$tds</tr></table>"
}

function Callout([string]$Kind, [string]$Title, $Lines) {
    $body = ''
    foreach ($l in (Arr $Lines)) { $body += "<div style=""font-family:$MONO;font-size:11.5px;color:$($C.ink);padding-top:3px"">$(Enc $l)</div>" }
    return "<table role=""presentation"" width=""100%"" cellpadding=""0"" cellspacing=""0"" style=""border-collapse:collapse;margin-top:10px""><tr><td style=""border-left:4px solid $($C[$Kind]);background:$($C[$Kind + '_bg']);padding:10px 12px""><div style=""font-size:12.5px;font-weight:700;color:$($C[$Kind])"">$(Enc $Title)</div>$body</td></tr></table>"
}

function NameCell($Name, $Sub) {
    $s = if ($Sub) { "<div style=""font-size:11px;color:$($C.muted);padding-top:1px"">$(Enc $Sub)</div>" } else { '' }
    return "$(Enc $Name)$s"
}

function StatePill($State, $OkText, $FailText) {
    switch ($State) {
        'ok'   { return (Pill $OkText 'ok') }
        'fail' { return (Pill $FailText 'fail') }
        'warn' { return (Pill 'WARNING' 'warn') }
        default { return (Pill 'SKIPPED' 'skip') }
    }
}

# ------------------------------------------------------------------
# Build the report
# ------------------------------------------------------------------
$isPatch  = ($r.type -eq 'patch')
$items    = Arr $r.items
$okItems  = @($items | Where-Object { $_.state -eq 'ok' }).Count
$badItems = @($items | Where-Object { $_.state -eq 'fail' }).Count
$cfg      = $r.configurator

$bannerKind = 'fail'
if ($r.result -like 'SUCCESS*') { $bannerKind = 'ok' }
elseif ($r.result -like 'NOTHING*') { $bannerKind = 'warn' }

$title = if ($isPatch) { 'System Platform Patch Report' } else { 'System Platform Install Report' }
$subtitle = (@($r.product, $r.machine, $r.dateText) | Where-Object { $_ }) -join '  |  '
$bannerDetail = "Exit code <span style=""font-family:$MONO;font-size:15px"">$(Enc $r.exitCode)</span>"
if ($finalStatus -eq 'ConfiguratorFailed') { $bannerKind = 'fail' }
elseif ($finalStatus -eq 'TimedOut') { $bannerKind = 'fail' }
elseif ($finalStatus -eq 'InstalledSetupStillRunning') { $bannerKind = 'warn' }
if ("$($r.setupExitCode)" -ne '' -and "$($r.setupExitCode)" -ne "$($r.exitCode)") {
    $bannerDetail += " &nbsp;&middot;&nbsp; Setup $(Enc $r.setupExitCode)"
}

# Configurator summary tile
$cfgTile = Pill 'NOT RUN' 'skip'
if ($cfg) {
    switch ($cfg.status) {
        'Pass'    { $cfgTile = (Pill 'PASS' 'ok') + (Muted "exit $($cfg.exitCode)") }
        'Fail'    { $cfgTile = (Pill 'FAILED' 'fail') + (Muted "exit $($cfg.exitCode)") }
        'Skipped' { $cfgTile = (Pill 'SKIPPED' 'skip') + (Muted $(if ($cfg.note) { $cfg.note } else { '' })) }
    }
}

$countPill = if ($badItems -gt 0) { Pill "$badItems FAILED" 'fail' } elseif ($items.Count -gt 0) { Pill 'ALL OK' 'ok' } else { Pill 'NONE' 'warn' }
$rebootTile = if ($r.reboot) { (Pill 'YES' 'warn') + $(if ($r.rebootCount) { Muted "$($r.rebootCount) item(s)" } else { '' }) } else { 'No' }

$pairs = @()
$pairs += , @('Machine', (Enc $r.machine))
$pairs += , @($(if ($isPatch) { 'Patches installed' } else { 'Components' }), "$okItems / $($items.Count) &nbsp;$countPill")
$pairs += , @('Duration', (Enc $r.duration))
$pairs += , @('Started', (Enc $r.startedText))
$pairs += , @('Finished', (Enc $r.finishedText))
if ($isPatch) {
    $pairs += , @('Reboot required', $rebootTile)
    $na = Arr $r.notApplicable
    $naText = if ($na.Count -gt 0) { "$($na.Count)" + (Muted (($na | Select-Object -First 4) -join ', ')) } else { '0' }
    $pairs += , @('Not applicable', $naText)
} else {
    $pairs += , @('Setup return code', $(if ("$($r.setupExitCode)" -ne '') { (Mono $r.setupExitCode) + $(if ($r.setupCodeText -and $r.setupCodeText -match '\((.+)\)') { Muted $Matches[1] } else { '' }) } else { '-' }))
    $pairs += , @('Reboot required', $rebootTile)
}
$pairs += , @('Configurator', $cfgTile)
$pairs += , @('Build', "<span style=""font-size:12px"">$(Enc $(if ($r.build) { $r.build } else { '-' }))</span>")

$sections = @()
$sections += Section 'Summary' ((KvGrid $pairs) + (CheckLine (Arr $r.checks)))

foreach ($fd in (Arr $r.failureDetails)) {
    $sections += Section 'What failed' (Callout 'fail' $fd.title $fd.lines)
}
if ($cfg -and $cfg.status -eq 'Fail') {
    $sections += Section 'What failed' (Callout 'fail' "Configurator failed (exit code $($cfg.exitCode))" @(
        $(if ($isPatch) { 'The patch itself is installed; configuration did not complete.' } else { 'The build is installed; configuration did not complete.' }),
        'See the batch log for the Configurator output.'))
}

# Phases (install)
$phases = Arr $r.phases
if ($phases.Count -gt 0) {
    $rows = foreach ($p in $phases) {
        $pp = switch ($p.state) { 'ok' { Pill $(if ($p.label) { $p.label } else { 'PASS' }) 'ok' } 'fail' { Pill $(if ($p.label) { $p.label } else { 'FAIL' }) 'fail' }
                                  'info' { Pill $(if ($p.label) { $p.label } else { 'STARTED' }) 'info' } default { Pill $(if ($p.label) { $p.label } else { 'SKIPPED' }) 'skip' } }
        @{ cells = @((Enc $p.name), (Enc $p.time), $pp) }
    }
    $sections += Section 'Phases' (Table @('Phase', 'Time', 'Result') @($rows) @($null, '140px', '110px') @('left', 'left', 'left'))
}

# Main items table
if ($items.Count -gt 0) {
    $rows = @(); $i = 0
    foreach ($it in $items) {
        $i++
        $res = StatePill $it.state 'INSTALLED' 'FAILED'
        if ($it.state -eq 'skip') { $res = Pill $(if ($it.label) { $it.label } else { 'PRESENT' }) 'skip' }
        if ($it.state -eq 'warn') { $res = Pill 'RETRIED' 'warn' }
        $codeCell = (Mono $it.code) + $(if ($it.codeText -and $it.state -ne 'ok') { "<div style=""font-size:10.5px;color:$($C.muted)"">$(Enc $it.codeText)</div>" } else { '' })
        $cells = @("<span style=""color:$($C.muted)"">$('{0:D2}' -f $i)</span>", (NameCell $it.name $it.sub), $res, $codeCell, (Enc $it.finished), (Enc $it.took))
        if ($isPatch) { $cells += $(if ($it.reboot) { Pill 'REBOOT' 'warn' } else { "<span style=""color:$($C.muted)"">-</span>" }) }
        $row = @{ cells = $cells }
        if ($it.state -eq 'fail') { $row.bg = $C.fail_bg }
        $rows += $row
    }
    if ($isPatch) {
        $sections += Section 'Patches' (Table @('#', 'Patch', 'Result', 'Code', 'Finished', 'Took', 'Reboot') $rows @('28px', $null, '86px', '48px', '64px', '56px', '68px') @('left', 'left', 'left', 'right', 'left', 'right', 'left')) 'in install order'
    } else {
        $sections += Section 'Components' (Table @('#', 'Component', 'Result', 'MSI', 'Finished', 'Took') $rows @('28px', $null, '86px', '48px', '64px', '60px') @('left', 'left', 'left', 'right', 'left', 'right')) 'in install order'
    }
}

# Post-install steps (patch)
$steps = Arr $r.steps
if ($steps.Count -gt 0) {
    $rows = foreach ($s in $steps) { @{ cells = @((Enc $s.name), (Enc $s.finished), (Mono $s.code), (StatePill $s.state 'PASS' 'FAILED')) } }
    $sections += Section 'Post-install steps' (Table @('Post-install step', 'Finished', 'Error code', 'Result') @($rows) @($null, '80px', '80px', '86px') @('left', 'left', 'right', 'left'))
}

# Configurator
if ($cfg) {
    $st = switch ($cfg.status) { 'Pass' { Pill 'PASS' 'ok' } 'Fail' { Pill 'FAILED' 'fail' } default { Pill 'SKIPPED' 'skip' } }
    $rows = @()
    if ($cfg.responseFile) { $rows += @{ cells = @('Response file', (Enc $cfg.responseFile)) } }
    if ($cfg.features)     { $rows += @{ cells = @('Features', (Enc $cfg.features)) } }
    if ($cfg.started -or $cfg.finished) { $rows += @{ cells = @('Started / finished', "$(Enc $cfg.started) &rarr; $(Enc $cfg.finished)") } }
    $resCell = $(if ("$($cfg.exitCode)" -ne '') { (Mono $cfg.exitCode) + ' &nbsp;' } else { '' }) + $st + $(if ($cfg.note) { Muted $cfg.note } else { '' })
    $rows += @{ cells = @('Result', $resCell) }
    $sections += Section 'Configuration' (Table @('Configurator', 'Value') $rows @('150px', $null) @('left', 'left'))
}

# Known messages - safe to ignore
$known = Arr $r.knownWarnings
if ($known.Count -gt 0) {
    $rows = foreach ($k in $known) {
        @{ cells = @((Enc $k.time), ((Enc $k.note) + "<div style=""font-size:11px;color:$($C.muted);font-family:$MONO;padding-top:2px"">$(Enc $k.text)</div>"), $(if ($k.count -gt 1) { "x$($k.count)" } else { '' }), (Pill 'SAFE TO IGNORE' 'skip')) }
    }
    $sections += Section 'Known messages' (Table @('First seen', 'Message', 'Times', '') @($rows) @('70px', $null, '44px', '110px') @('left', 'left', 'right', 'left')) '- listed in KnownInstallMessages.txt, did not decide the result'
}

# Warnings
$warns = Arr $r.warnings
if ($warns.Count -gt 0) {
    $lines = foreach ($w in ($warns | Select-Object -First 15)) { "$($w.time)  $($w.text)" }
    $more = if ($warns.Count -gt 15) { " (first 15 of $($warns.Count))" } else { '' }
    $sections += Section 'Warnings' (Callout 'warn' "$($warns.Count) warning(s) - did not decide the result$more" @($lines))
}

# Logs
$logs = Arr $r.logs
if ($logs.Count -gt 0) {
    $rows = foreach ($l in $logs) { @{ cells = @((Enc $l.name), (Enc $l.path)) } }
    $sections += Section 'Logs' (Table @('Log', 'Location') @($rows) @('150px', $null) @('left', 'left'))
}

$foot = "<div style=""padding-top:2px"">$($r.legend)</div><div style=""padding-top:2px"">Generated by $(Enc $r.generatedBy) on $(Enc $r.machine) at $(Enc (Get-Date -Format 'dd MMM yyyy HH:mm:ss')). Sources: $(Enc $r.sources).</div>"

$htmlDoc = @"
<!DOCTYPE html>
<html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>$(Enc $title) - $(Enc $r.machine)</title></head>
<body style="margin:0;padding:0;background:$($C.bg)">
<table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="background:$($C.bg)"><tr><td align="center" style="padding:24px 12px">
<table role="presentation" width="760" cellpadding="0" cellspacing="0" style="width:760px;max-width:100%;background:$($C.card);border:1px solid $($C.line);font-family:$FONT">
  <tr><td style="background:$($C.navy);padding:20px 28px">
    <div style="font-size:20px;font-weight:700;color:#FFFFFF">$(Enc $title)</div>
    <div style="font-size:12.5px;color:#C9D4E3;padding-top:4px">$(Enc $subtitle)</div>
  </td></tr>
  <tr><td style="background:$($C[$bannerKind + '_bg']);border-bottom:1px solid $($C.line);padding:14px 28px">
    <table role="presentation" width="100%" cellpadding="0" cellspacing="0"><tr>
      <td style="font-size:18px;font-weight:700;color:$($C[$bannerKind])">$(Enc $r.result)<div style="font-size:12.5px;font-weight:400;padding-top:3px">$(Enc $finalReason)</div></td>
      <td align="right" style="font-size:12.5px;color:$($C[$bannerKind]);font-weight:600">$bannerDetail</td>
    </tr></table>
  </td></tr>
  $($sections -join "`n")
  <tr><td style="padding:22px 28px 24px 28px">
    <div style="border-top:1px solid $($C.line);padding-top:12px;font-size:11px;color:$($C.muted);line-height:1.5">$foot</div>
  </td></tr>
</table>
</td></tr></table>
</body></html>
"@

$out = $r.htmlFile
if (-not $out) { $out = [IO.Path]::ChangeExtension($ResultJson, '.html') }
[IO.File]::WriteAllText($out, $htmlDoc, (New-Object System.Text.UTF8Encoding $true))
$latest = Join-Path (Split-Path $out) $(if ($isPatch) { 'PatchReport_Latest.html' } else { 'InstallReport_Latest.html' })
Copy-Item -LiteralPath $out -Destination $latest -Force -ErrorAction SilentlyContinue
Write-Host "[INFO] HTML report : $out"
Write-Host "[INFO] Latest copy : $latest"

# Fixed names per machine and build, so the controller and the mail can link them
$sumMachine = if ($r.machine) { "$($r.machine)".ToLower() } else { "$env:COMPUTERNAME".ToLower() }
$sumBuild = if ($r.build) { ("$($r.build)" -replace '[\\/:*?"<>|\s]', '_') } else { 'unknown' }
$sumBase = Join-Path (Split-Path $out) ("{0}Summary_{1}_{2}" -f $(if ($isPatch) { 'Patch' } else { 'Install' }), $sumMachine, $sumBuild)
$summaryHtml = "$sumBase.html"
$summaryJson = "$sumBase.json"
Copy-Item -LiteralPath $out -Destination $summaryHtml -Force -ErrorAction SilentlyContinue
Copy-Item -LiteralPath $ResultJson -Destination $summaryJson -Force -ErrorAction SilentlyContinue
Write-Host "[INFO] Summary     : $summaryHtml"

# Copy to the controller so the mail can link it
$copiedTo = ''
if ($CopyTo) {
    try {
        New-Item -ItemType Directory -Force -Path $CopyTo -ErrorAction Stop | Out-Null
        Copy-Item -LiteralPath $out, $ResultJson -Destination $CopyTo -Force -ErrorAction Stop
        foreach ($s in @($summaryHtml, $summaryJson)) { if (Test-Path -LiteralPath $s) { Copy-Item -LiteralPath $s -Destination $CopyTo -Force -ErrorAction SilentlyContinue } }
        Copy-Item -LiteralPath $out -Destination (Join-Path $CopyTo $(if ($isPatch) { 'PatchReport_Latest.html' } else { 'InstallReport_Latest.html' })) -Force -ErrorAction SilentlyContinue
        foreach ($l in (Arr $r.logs)) {
            $lp = ("$($l.path)" -replace '\s+\(\d+ files\)$', '').TrimEnd('\', ' ')
            if ($lp -and (Test-Path -LiteralPath $lp -PathType Leaf)) { Copy-Item -LiteralPath $lp -Destination $CopyTo -Force -ErrorAction SilentlyContinue }
        }
        $copiedTo = $CopyTo
        Write-Host "[INFO] Copied to   : $CopyTo"
    } catch {
        Write-Host "[WARN] Could not copy the report to $CopyTo - $($_.Exception.Message)" -ForegroundColor Yellow
    }
}
if ($PrintStatus) {
    # Plain-text status table for the console / TestAgent output
    $mname = if ($r.machine) { "$($r.machine)" } else { "$env:COMPUTERNAME" }
    $kind  = if ($isPatch) { 'PATCH' } else { 'INSTALL' }
    $bar   = '=' * 78
    Write-Host ''
    Write-Host $bar -ForegroundColor Cyan
    Write-Host "$kind STATUS - $mname" -ForegroundColor Cyan
    if ($r.build) { Write-Host "Build : $($r.build)" }
    Write-Host $bar -ForegroundColor Cyan
    Write-Host (' {0,-3} {1,-44} {2,-10} {3,6}  {4,-8}' -f '#', $(if ($isPatch) { 'Patch' } else { 'Component' }), 'Status', 'Code', 'Took')
    Write-Host (' {0,-3} {1,-44} {2,-10} {3,6}  {4,-8}' -f '---', ('-' * 44), ('-' * 10), '------', '--------')
    $i = 0
    foreach ($it in $items) {
        $i++
        $nm = "$($it.name)"; if ($nm.Length -gt 44) { $nm = $nm.Substring(0, 41) + '...' }
        $stTxt = switch ($it.state) { 'ok' { 'INSTALLED' } 'fail' { 'FAILED' } 'warn' { 'RETRIED' } default { 'PRESENT' } }
        if ($isPatch -and $it.reboot -and $it.state -eq 'ok') { $stTxt = 'INST+RBT' }
        $col = switch ($it.state) { 'ok' { 'Green' } 'fail' { 'Red' } default { 'Gray' } }
        $why = if ($it.state -ne 'ok' -and $it.codeText) { "  $($it.codeText)" } else { '' }
        Write-Host (' {0,-3:D2} {1,-44} {2,-10} {3,6}  {4,-8}{5}' -f $i, $nm, $stTxt, "$($it.code)", "$($it.took)", $why) -ForegroundColor $col
    }
    if ($items.Count -eq 0) { Write-Host '     (no components found in the logs)' -ForegroundColor Yellow }
    foreach ($s in $steps) {
        $col = if ($s.state -eq 'ok') { 'Green' } else { 'Red' }
        Write-Host (' {0,-3} {1,-44} {2,-10} {3,6}' -f '--', "Step: $($s.name)", $(if ($s.state -eq 'ok') { 'DONE' } else { 'FAILED' }), "$($s.code)") -ForegroundColor $col
    }
    if ($cfg) {
        $cTxt = switch ($cfg.status) { 'Pass' { 'DONE' } 'Fail' { 'FAILED' } default { 'SKIPPED' } }
        $col  = switch ($cfg.status) { 'Pass' { 'Green' } 'Fail' { 'Red' } default { 'Gray' } }
        Write-Host (' {0,-3} {1,-44} {2,-10} {3,6}  {4}' -f '--', 'Configurator', $cTxt, "$($cfg.exitCode)", "$($cfg.note)") -ForegroundColor $col
    }
    Write-Host $bar -ForegroundColor Cyan
    Write-Host ("{3} : {0} of {1} installed{2}" -f $okItems, $items.Count, $(if ($badItems) { ", $badItems FAILED" } else { '' }), $(if ($isPatch) { 'Patches   ' } else { 'Components' }))
    if ("$($r.setupExitCode)" -ne '') { Write-Host "Setup code : $(if ($r.setupCodeText) { $r.setupCodeText } else { $r.setupExitCode })" }
    if ($r.knownWarnings) { Write-Host "Known msgs : $(@($r.knownWarnings).Count) (safe to ignore - see the report)" -ForegroundColor DarkYellow }
    if ($r.reboot) { Write-Host 'Reboot     : required' -ForegroundColor Yellow }
    Write-Host ("Result     : {0}  (exit code {1})" -f $r.result, $r.exitCode)
    Write-Host "Reason     : $finalReason" -ForegroundColor $(if ($bannerKind -eq 'ok') { 'Green' } elseif ($bannerKind -eq 'warn') { 'Yellow' } else { 'Red' })
    Write-Host "Report     : $out"
    if ($copiedTo) { Write-Host "Controller : $copiedTo" }
    Write-Host $bar -ForegroundColor Cyan
}
if ($ResultLine) {
    # One machine-readable line, always last - the controller reads it
    $mname = if ($r.machine) { "$($r.machine)" } else { "$env:COMPUTERNAME" }
    $okC = if ($null -ne $r.componentsOk) { $r.componentsOk } else { $okItems }
    $totC = if ($null -ne $r.componentsTotal) { $r.componentsTotal } else { $items.Count }
    $setupTxt = if ("$($r.setupExitCode)" -ne '') { "$($r.setupExitCode)" } else { '-' }
    $dur = if ($r.durationHms) { $r.durationHms } else { "$($r.duration)" -replace '\s', '' }
    $cfgTxt = if ($r.configurator) { "$($r.configurator.status)" } else { 'NotRun' }
    $logPath = @(Arr $r.logs | Where-Object { $_.name -eq 'Batch log' } | ForEach-Object { "$($_.path)" }) + @(Arr $r.logs | ForEach-Object { "$($_.path)" })
    Write-Host (Format-ResultLine $finalStatus $mname "$($r.build)" "$okC" "$totC" $setupTxt $cfgTxt $dur "$($r.exitCode)" $finalReason $(if ($logPath.Count) { $logPath[0] } else { '' }))
}
