<#
.SYNOPSIS
    Run 39abaa fix 1: wait until every agent of the pipeline's group is online (then settle) before the test stages.

.DESCRIPTION
    Default is REPORT ONLY: writes the proposed WatchList.xml to -OutDir, prints every change, touches nothing on the
    controller. -Apply writes it, and only when:
      - the controller's deployed TestControllerGrpc.Core.dll has the WaitForAgents built-in (an older controller would
        try to start a program called "WaitForAgents" and fail the step), and
      - no agent lock is held (no pipeline running).
    Before writing, WatchList.xml is copied to <ServiceRoot>\_waitnodes_backup\<timestamp>\.

    Changes:
      - Templates WaitWarmNodes and WaitSanityNodes: one controller step,
        WaitForAgents [_AgentsGroup] /poll:15 /timeout:1200 /settle:300 (fails naming the agents still offline).
      - <Ref TemplateID="WaitWarmNodes"/> right before every <Ref TemplateID="WarmTestPrep"/>, i.e. after the install
        and patch Refs of the WARM Setup pipelines.
      - <Ref TemplateID="WaitSanityNodes"/> right before every SmokeSanity / SmokeSanityPatch Ref.
    Re-running is safe: each change is skipped when already present.

.EXAMPLE
    .\Set-WaitNodesLiveConfig.ps1            # report only
    .\Set-WaitNodesLiveConfig.ps1 -Apply     # after the controller build with WaitForAgents is deployed
#>
[CmdletBinding()]
param(
    [string]$Controller = 'JVGR22',
    [string]$ServiceRoot = '',
    [int]$PollSeconds = 15,
    [int]$TimeoutSeconds = 1200,
    [int]$SettleSeconds = 300,
    [string]$OutDir = (Join-Path $env:TEMP 'WaitNodes'),
    [switch]$Apply
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not $ServiceRoot) { $ServiceRoot = "\\$Controller\C`$\TestControllerService" }
$watchListPath = Join-Path $ServiceRoot 'WatchList.xml'
if (-not (Test-Path -LiteralPath $watchListPath)) { throw "Not found: $watchListPath" }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$changes = New-Object System.Collections.Generic.List[string]

function Note([string]$text) { $changes.Add($text); Write-Host "  CHANGE  $text" }
function Skip([string]$text) { Write-Host "  ok      $text" -ForegroundColor DarkGray }

$xml = New-Object System.Xml.XmlDocument
$xml.PreserveWhitespace = $true
$xml.Load($watchListPath)

# Each template waits for its stage group; the Refs that need it come right after the install/patch Refs.
$waits = @(
    @{ Id = 'WaitWarmNodes';   Group = 'Wait for WARM nodes';   Before = @('WarmTestPrep') },
    @{ Id = 'WaitSanityNodes'; Group = 'Wait for Sanity nodes'; Before = @('SmokeSanity', 'SmokeSanityPatch') }
)

$anyTemplate = $xml.SelectSingleNode('//Template')
if (-not $anyTemplate) { throw 'No <Template> found - cannot tell where templates live.' }
$templates = $anyTemplate.ParentNode
$templateIndent = if ($anyTemplate.PreviousSibling -and $anyTemplate.PreviousSibling.NodeType -eq 'Whitespace') { $anyTemplate.PreviousSibling.Value } else { "`r`n    " }

foreach ($w in $waits) {
    if ($xml.SelectSingleNode("//Template[@ID='$($w.Id)']")) { Skip "Template $($w.Id)"; continue }

    $template = $xml.CreateElement('Template')
    $template.SetAttribute('ID', $w.Id)
    $group = $xml.CreateElement('ActionGroup')
    $group.SetAttribute('Tag', "$($w.Group) online, then settle")
    $group.SetAttribute('ExecutionType', 'Sequential')
    $group.SetAttribute('FailAndContinue', 'false')
    $step = $xml.CreateElement('Action')
    foreach ($a in @(@('Type', 'RunCommand'), @('Command', 'WaitForAgents'),
                     @('Parameters', "[_AgentsGroup] /poll:$PollSeconds /timeout:$TimeoutSeconds /settle:$SettleSeconds"),
                     @('Timeout', [string]($TimeoutSeconds + $SettleSeconds + 300)), @('FailAndContinue', 'false'),
                     @('Tag', 'Wait until every [_AgentsGroup] agent is online'))) { $step.SetAttribute($a[0], $a[1]) }
    $group.AppendChild($step) | Out-Null
    $template.AppendChild($group) | Out-Null

    $last = @($templates.SelectNodes('Template'))[-1]
    $ws = $xml.CreateWhitespace($templateIndent)
    $templates.InsertAfter($ws, $last) | Out-Null
    $templates.InsertAfter($template, $ws) | Out-Null
    Note "Template $($w.Id): WaitForAgents [_AgentsGroup] (poll $PollSeconds s, timeout $TimeoutSeconds s, settle $SettleSeconds s)"
}

foreach ($w in $waits) {
    foreach ($target in $w.Before) {
        foreach ($ref in @($xml.SelectNodes("//WatchItem//Ref[@TemplateID='$target']"))) {
            $pipeline = $ref.SelectSingleNode('ancestor::WatchItem').GetAttribute('Tag')
            $prev = $ref.PreviousSibling
            while ($prev -and $prev.NodeType -ne [System.Xml.XmlNodeType]::Element) { $prev = $prev.PreviousSibling }
            if ($prev -and $prev.LocalName -eq 'Ref' -and $prev.GetAttribute('TemplateID') -eq $w.Id) { Skip "$pipeline : $($w.Id) before $target"; continue }

            $indent = if ($ref.PreviousSibling -and $ref.PreviousSibling.NodeType -eq 'Whitespace') { $ref.PreviousSibling.Value } else { '' }
            $newRef = $xml.CreateElement('Ref')
            $newRef.SetAttribute('TemplateID', $w.Id)
            $ref.ParentNode.InsertBefore($newRef, $ref) | Out-Null
            if ($indent) { $ref.ParentNode.InsertBefore($xml.CreateWhitespace($indent), $ref) | Out-Null }
            Note "$pipeline : Ref $($w.Id) before $target"
        }
    }
}

$proposedXml = Join-Path $OutDir 'WatchList.xml'
$settings = New-Object System.Xml.XmlWriterSettings
$hasBom = ([IO.File]::ReadAllBytes($watchListPath)[0..2] -join ',') -eq '239,187,191'
$settings.Encoding = New-Object System.Text.UTF8Encoding($hasBom)
# Replace (not None): newlines inside attributes such as a mail Body must stay &#xA;, not become real line breaks.
$settings.NewLineHandling = [System.Xml.NewLineHandling]::Replace
$settings.NewLineChars = "`r`n"
$writer = [System.Xml.XmlWriter]::Create($proposedXml, $settings)
try { $xml.Save($writer) } finally { $writer.Dispose() }

Write-Host ""
Write-Host "$($changes.Count) change(s). Proposed file: $proposedXml"
if ($changes.Count -eq 0) { Write-Host 'Already up to date.'; return }
if (-not $Apply) { Write-Host 'Report only - nothing written. Re-run with -Apply after the controller build with WaitForAgents is deployed.'; return }

# ── Apply guards ──────────────────────────────────────────────────────────────
$coreDll = Join-Path $ServiceRoot 'TestControllerGrpc.Core.dll'
if ([Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($coreDll)).IndexOf('WaitForAgentsAsync') -lt 0) {
    throw "The controller at $ServiceRoot has no WaitForAgents built-in yet ($coreDll). Deploy it first; nothing written."
}
$locksFile = Join-Path $ServiceRoot 'Logs\agent-locks.json'
if ((Test-Path -LiteralPath $locksFile) -and @((Get-Content -LiteralPath $locksFile -Raw | ConvertFrom-Json).Locks).Count -gt 0) {
    throw "Agent locks are held ($locksFile) - a pipeline is running. Try again when it has finished; nothing written."
}

$backupDir = Join-Path $ServiceRoot ("_waitnodes_backup\" + (Get-Date -Format 'yyyyMMdd_HHmmss'))
New-Item -ItemType Directory -Force -Path $backupDir | Out-Null
Copy-Item -LiteralPath $watchListPath -Destination $backupDir
Write-Host "Backup:    $backupDir"

$tmp = "$watchListPath.waitnodes.tmp"
Copy-Item -LiteralPath $proposedXml -Destination $tmp -Force
Move-Item -LiteralPath $tmp -Destination $watchListPath -Force
if ((Get-FileHash -LiteralPath $proposedXml).Hash -ne (Get-FileHash -LiteralPath $watchListPath).Hash) { throw "Write check failed for $watchListPath. Restore from $backupDir." }
Write-Host "Applied. The controller hot-reloads WatchList.xml; run Validate All."
Write-Host "Undo: copy WatchList.xml back from $backupDir."
