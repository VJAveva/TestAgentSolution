<#
.SYNOPSIS
    PatchBuild Part 6: switch the live SP2023R2SP2 pipeline on a controller to the patch-build model.

.DESCRIPTION
    Default is REPORT ONLY: builds the proposed WatchList.xml and pipeline config under -OutDir, prints every change,
    and touches nothing on the controller. -Apply writes them, and only when:
      - the controller's deployed TestControllerGrpc.Core.dll contains the PatchBuild code (an older controller
        drops RunWhen on save and cannot resolve the per-patch tokens), and
      - no agent lock is held (no pipeline running).
    Before writing, both files are copied to <ServiceRoot>\_patchbuild_backup\<timestamp>\.

    Changes (docs/features/PatchBuild/PatchBuild_Requirement.md, Part 6):
      WatchList.xml
        - InstallPatch template: installer arguments -> "[_PatchDropLocation]" "[_PatchSetup]" "[_PatchResponse]"
          (was "... 30": the 3rd argument is the ResponseFolder).
        - After each patch restart: settle on the controller, then a no-op on the agent. The reboot wait returns as soon
          as the agent answers Ready, which a delayed "shutdown /t 90" still does, so without this the next patch pass
          could start right before the reboot.
        - The pipeline's <Ref TemplateID="InstallPatch"> gets RunWhen="EachPatch".
        - The pipeline's WatchItem gets PatchEnabled="true" and PatchBuildBasePath.
        - The pipeline's mail title uses [_BuildLabel] instead of [_BuildNumber].
      Pipeline config JSON
        - Global: removes the fixed _PatchSetup and the share-root _PatchDropLocation (both are per patch now).
        - Pipelines[<tag>]: sets _PatchBuilds.
    Re-running is safe: each change is skipped when already present.

.EXAMPLE
    .\Set-PatchBuildLiveConfig.ps1                      # report only
    .\Set-PatchBuildLiveConfig.ps1 -Apply               # after the PatchBuild controller build is deployed
#>
[CmdletBinding()]
param(
    [string]$Controller = 'JVGR22',
    [string]$ServiceRoot = '',
    [string]$PipelineTag = 'SP2023R2SP2 - Sanity 5 Nodes Smoke E2E',
    [string]$ConfigRelativePath = 'Parameters\SP2023R2SP2\SP2023R2SP2-pipeline-config.json',
    [string]$PatchBuilds = 'OAK_SP2023R2SP2-P01_20261118.3',
    [string]$PatchBuildBasePath = '\\DevTFSBldoaksp\REPL\Ado\SP-Patch\',
    [int]$SettleSeconds = 180,
    [string]$OutDir = (Join-Path $env:TEMP 'PatchBuildPart6'),
    [switch]$Apply
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not $ServiceRoot) { $ServiceRoot = "\\$Controller\C`$\TestControllerService" }
$watchListPath = Join-Path $ServiceRoot 'WatchList.xml'
$configPath = Join-Path $ServiceRoot $ConfigRelativePath
$changes = New-Object System.Collections.Generic.List[string]

function Note([string]$text) { $changes.Add($text); Write-Host "  CHANGE  $text" }
function Skip([string]$text) { Write-Host "  ok      $text" -ForegroundColor DarkGray }

foreach ($p in $watchListPath, $configPath) {
    if (-not (Test-Path -LiteralPath $p)) { throw "Not found: $p" }
}
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

# ── WatchList.xml ─────────────────────────────────────────────────────────────
Write-Host "WatchList: $watchListPath"
$xml = New-Object System.Xml.XmlDocument
$xml.PreserveWhitespace = $true
$xml.Load($watchListPath)

$template = $xml.SelectSingleNode("//Template[@ID='InstallPatch']")
if (-not $template) { throw "Template 'InstallPatch' not found." }

$newArgs = '"[_PatchDropLocation]" "[_PatchSetup]" "[_PatchResponse]"'
foreach ($install in @($template.SelectNodes(".//Action[@Command='[_PatchInstaller]']"))) {
    $tag = $install.GetAttribute('Tag')
    if ($install.GetAttribute('Parameters') -ne $newArgs) {
        Note "$tag : Parameters '$($install.GetAttribute('Parameters'))' -> '$newArgs'"
        $install.SetAttribute('Parameters', $newArgs)
    } else { Skip "$tag : arguments" }

    # The restart that follows this install in the same group, then settle + agent check after it.
    $restart = $install.NextSibling
    while ($restart -and $restart.NodeType -ne [System.Xml.XmlNodeType]::Element) { $restart = $restart.NextSibling }
    if (-not $restart -or $restart.GetAttribute('IsReboot') -ne 'true') { Skip "$tag : no restart follows, no wait added"; continue }

    $agent = $restart.GetAttribute('AgentName')
    $settleTag = "Wait for $agent after patch restart"
    $checkTag = "Check $agent is back after patch restart"
    if ($template.SelectSingleNode(".//Action[@Tag='$settleTag']")) { Skip "$tag : wait already present"; continue }

    $indent = $restart.PreviousSibling.Value   # whitespace before the restart line, reused for the new lines
    $settle = $xml.CreateElement('Action')
    foreach ($a in @(@('Type', 'RunCommand'), @('Command', 'cmd'),
                     @('Parameters', "/c ping -n $($SettleSeconds + 1) 127.0.0.1 > nul"),
                     @('Timeout', [string]($SettleSeconds + 120)), @('Tag', $settleTag))) { $settle.SetAttribute($a[0], $a[1]) }
    $check = $xml.CreateElement('Action')
    foreach ($a in @(@('Type', 'RunRemoteCommand'), @('AgentName', $agent), @('Command', 'cmd'),
                     @('Parameters', '/c echo agent back'), @('Timeout', '900'), @('PollInterval', '5000'),
                     @('Tag', $checkTag))) { $check.SetAttribute($a[0], $a[1]) }

    $parent = $restart.ParentNode
    $after = $restart
    foreach ($new in $settle, $check) {
        $ws = $xml.CreateWhitespace($indent)
        $parent.InsertAfter($ws, $after) | Out-Null
        $parent.InsertAfter($new, $ws) | Out-Null
        $after = $new
    }
    Note "$tag : added '$settleTag' ($SettleSeconds s) and '$checkTag'"
}

$watchItem = $xml.SelectSingleNode("//WatchItem[@Tag='$PipelineTag']")
if (-not $watchItem) { throw "WatchItem '$PipelineTag' not found." }

foreach ($ref in @($watchItem.SelectNodes(".//Ref[@TemplateID='InstallPatch']"))) {
    if ($ref.GetAttribute('RunWhen') -ne 'EachPatch') { $ref.SetAttribute('RunWhen', 'EachPatch'); Note "Ref InstallPatch : RunWhen=EachPatch" }
    else { Skip "Ref InstallPatch : RunWhen" }
}
if ($watchItem.GetAttribute('PatchEnabled') -ne 'true') { $watchItem.SetAttribute('PatchEnabled', 'true'); Note "WatchItem : PatchEnabled=true" }
else { Skip "WatchItem : PatchEnabled" }
if ($watchItem.GetAttribute('PatchBuildBasePath') -ne $PatchBuildBasePath) {
    $watchItem.SetAttribute('PatchBuildBasePath', $PatchBuildBasePath); Note "WatchItem : PatchBuildBasePath=$PatchBuildBasePath"
} else { Skip "WatchItem : PatchBuildBasePath" }

foreach ($mail in @($watchItem.SelectNodes(".//Action[@Type='SendMail']"))) {
    $title = $mail.GetAttribute('Title')
    if ($title -like '*`[_BuildNumber`]*') {
        $mail.SetAttribute('Title', $title.Replace('[_BuildNumber]', '[_BuildLabel]'))
        Note "Mail '$($mail.GetAttribute('Tag'))' : title uses [_BuildLabel]"
    } else { Skip "Mail '$($mail.GetAttribute('Tag'))' : title" }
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

# ── Pipeline config JSON (text edit, so every other line and its formatting is untouched) ─────────
Write-Host "Config:    $configPath"
$lines = New-Object System.Collections.Generic.List[string]
$lines.AddRange([string[]](Get-Content -LiteralPath $configPath -Encoding UTF8))
$before = Get-Content -LiteralPath $configPath -Raw -Encoding UTF8 | ConvertFrom-Json

$globalStart = ($lines | Select-String -Pattern '^\s*"Global"\s*:\s*\{' | Select-Object -First 1).LineNumber
$profilesStart = ($lines | Select-String -Pattern '^\s*"Profiles"\s*:\s*\{' | Select-Object -First 1).LineNumber
if (-not $globalStart -or -not $profilesStart) { throw "Could not find the Global / Profiles sections in $configPath." }
foreach ($key in '_PatchSetup', '_PatchDropLocation') {
    $hit = $null
    for ($i = $globalStart; $i -lt $profilesStart - 1; $i++) { if ($lines[$i] -match "^\s*`"$key`"\s*:") { $hit = $i; break } }
    if ($null -eq $hit) { Skip "Global : $key absent"; continue }
    $wasLast = $lines[$hit].TrimEnd() -notmatch ',$'
    $lines.RemoveAt($hit); $profilesStart--
    if ($wasLast) { $lines[$hit - 1] = $lines[$hit - 1].TrimEnd().TrimEnd(',') }
    Note "Global : removed $key"
}

$escapedTag = [regex]::Escape($PipelineTag)
$pipeLine = ($lines | Select-String -Pattern "^\s*`"$escapedTag`"\s*:\s*\{" | Select-Object -Last 1).LineNumber
if (-not $pipeLine) { throw "Pipelines entry '$PipelineTag' not found in $configPath." }
$existing = $null
for ($i = $pipeLine; $i -lt $lines.Count -and $lines[$i] -notmatch '^\s*\}'; $i++) { if ($lines[$i] -match '^\s*"_PatchBuilds"\s*:') { $existing = $i } }
$entry = '"_PatchBuilds": ' + ($PatchBuilds | ConvertTo-Json)
if ($null -ne $existing) {
    $comma = if ($lines[$existing].TrimEnd().EndsWith(',')) { ',' } else { '' }
    $newLine = ($lines[$existing] -replace '^(\s*).*$', '$1') + $entry + $comma
    if ($lines[$existing] -ne $newLine) { $lines[$existing] = $newLine; Note "Pipelines[$PipelineTag] : _PatchBuilds=$PatchBuilds" }
    else { Skip "Pipelines[$PipelineTag] : _PatchBuilds" }
} else {
    $indent = $lines[$pipeLine] -replace '^(\s*).*$', '$1'
    $lines.Insert($pipeLine, "$indent$entry,")
    Note "Pipelines[$PipelineTag] : _PatchBuilds=$PatchBuilds"
}

$proposedJson = Join-Path $OutDir (Split-Path $configPath -Leaf)
[IO.File]::WriteAllLines($proposedJson, $lines, (New-Object System.Text.UTF8Encoding($false)))

# The text edit must leave every other value exactly as it was (key order does not matter to the loader).
function Canonical($node) {
    if ($node -is [System.Management.Automation.PSCustomObject]) {
        $sorted = [ordered]@{}
        foreach ($prop in ($node.PSObject.Properties | Sort-Object Name)) { $sorted[$prop.Name] = Canonical $prop.Value }
        return $sorted
    }
    return $node
}
$after = Get-Content -LiteralPath $proposedJson -Raw -Encoding UTF8 | ConvertFrom-Json
foreach ($section in 'Global', 'Profiles', 'Pipelines') {
    $old = $before.$section | ConvertTo-Json -Depth 10 | ConvertFrom-Json
    foreach ($k in '_PatchSetup', '_PatchDropLocation') { if ($section -eq 'Global') { $old.PSObject.Properties.Remove($k) } }
    if ($section -eq 'Pipelines') { $old.$PipelineTag | Add-Member -NotePropertyName '_PatchBuilds' -NotePropertyValue $PatchBuilds -Force }
    if (((Canonical $old) | ConvertTo-Json -Depth 10 -Compress) -ne ((Canonical $after.$section) | ConvertTo-Json -Depth 10 -Compress)) {
        throw "Proposed config changes more than intended in '$section'. Nothing written. Compare $proposedJson with $configPath."
    }
}

Write-Host ""
Write-Host "$($changes.Count) change(s). Proposed files: $OutDir"
if ($changes.Count -eq 0) { Write-Host 'Already up to date.'; return }
if (-not $Apply) { Write-Host 'Report only - nothing written. Re-run with -Apply after the PatchBuild controller build is deployed.'; return }

# ── Apply guards ──────────────────────────────────────────────────────────────
$coreDll = Join-Path $ServiceRoot 'TestControllerGrpc.Core.dll'
$bytes = [IO.File]::ReadAllBytes($coreDll)
if ([Text.Encoding]::ASCII.GetString($bytes).IndexOf('PatchBuildsField') -lt 0) {
    throw "The controller at $ServiceRoot does not run the PatchBuild code yet ($coreDll). Deploy it first; nothing written."
}
$locksFile = Join-Path $ServiceRoot 'Logs\agent-locks.json'
if ((Test-Path -LiteralPath $locksFile) -and @((Get-Content -LiteralPath $locksFile -Raw | ConvertFrom-Json).Locks).Count -gt 0) {
    throw "Agent locks are held ($locksFile) - a pipeline is running. Try again when it has finished; nothing written."
}

$backupDir = Join-Path $ServiceRoot ("_patchbuild_backup\" + (Get-Date -Format 'yyyyMMdd_HHmmss'))
New-Item -ItemType Directory -Force -Path $backupDir | Out-Null
Copy-Item -LiteralPath $watchListPath, $configPath -Destination $backupDir
Write-Host "Backup:    $backupDir"

foreach ($pair in @(@($proposedJson, $configPath), @($proposedXml, $watchListPath))) {
    $tmp = "$($pair[1]).part6.tmp"
    Copy-Item -LiteralPath $pair[0] -Destination $tmp -Force
    Move-Item -LiteralPath $tmp -Destination $pair[1] -Force
    if ((Get-FileHash -LiteralPath $pair[0]).Hash -ne (Get-FileHash -LiteralPath $pair[1]).Hash) { throw "Write check failed for $($pair[1]). Restore from $backupDir." }
}
Write-Host "Applied. The controller hot-reloads WatchList.xml; check its log for 'Hot-reloaded' and run pre-flight on '$PipelineTag'."
Write-Host "Undo: copy both files back from $backupDir."
