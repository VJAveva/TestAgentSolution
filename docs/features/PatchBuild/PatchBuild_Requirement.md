# Requirement — Patch build support in Node Properties (release build + patch on top)

**Context:** we install a **release (product) build**, then install a **patch** on top of it and test.
Product builds and patch builds live in different places and have different names:

| | Example | Base path |
|---|---|---|
| Product build | `OAK_SP-2023-R2-SP2_20260926.2` | `\\DevTFSBldoaksp\REPL\Ado\SP-2023-R2-SP2\` |
| Patch build | `OAK_SP2023R2SP2-P01_20261118.3` (folders BuildInfo, CCM, Deliverables, x64) | `\\DevTFSBldoaksp\REPL\Ado\SP-Patch\` |

The `InstallPatch` template already uses `[_PatchInstaller]`, `[_PatchDropLocation]`, `[_PatchSetup]`, but the
pipeline (WatchItem) Node Properties only has fields for the product build. The user must type patch values
into JSON by hand.

**Goal:** a pipeline can say "this run includes a patch"; then the same build fields, browse and save options
exist for the patch, kept separate from the product build. A run may install **one or more** patches in order.

**Design approved 2026-11-20** (replaces the single-patch draft):
- One parameter key holds an ordered list: `_PatchBuilds` = `<folder>;<folder>` (install order).
  Default is **one patch** (the latest selected): System Platform patches are normally cumulative. A list is
  for patch-upgrade testing (P01 then P02). The cumulative rule is not hard-coded until the release team confirms it.
- Per-patch values are derived at run time and never saved: `[_PatchBuildNumber]`, `[_PatchDropLocation]`,
  `[_PatchSetup]`, `[_PatchIndex]`, `[_PatchCount]` (section 3).
- `_PatchSetup` is always read from the chosen patch folder (`<folder>\Deliverables\System Platform\*_PatchNN.exe`),
  never a fixed value.
- Release match uses the **installer file name** (`SP2023R2SP2_Patch01.exe` -> release `SP2023R2SP2`, patch 01),
  not the folder name: the share holds folders like `OAK_26.0.1_*` and `OAK_HistMSI-SP2P01_*`.

### Facts measured 2026-11-20 (Part 0)
| Item | Fact |
|---|---|
| Patch folder | `BuildInfo\BuildInfo.txt` (build id), `CCM\`, `Deliverables\System Platform\<Release>_PatchNN.exe`, `Deliverables\System Platform\Patches\CD-*\*.msp`, `x64\` |
| Share | 73 folders; 31 `OAK_SP2023R2SP2-P01_*`, 20 `OAK_26.0.1_*`, the rest branch/test names |
| `Install_WSP_Patch.bat` usage | `Install_WSP_Patch.bat "FullPathToSetup.exe" [ResponseFolder]` or `Install_WSP_Patch.bat BuildRoot SetupExe [ResponseFolder]` |
| Third argument | **ResponseFolder** ("create a response file here (setup /List) and install with it"). The live template passes `30`, so the script was told to use a folder called `30`. Fix: pass `"[_PatchResponse]"` (key exists). Timeout comes only from `PATCH_TIMEOUT_MIN` (default 90 min). |
| Exit codes | 0 installed, **3010 installed + restart needed**, 1 failed, 2 timed out, 3 nothing applicable, 4 Configurator failed |
| Live config (JVGR22) | `_PatchDropLocation` = share root (doubled `\\` mid-path), `_PatchSetup` = `SP2023R2SP2_Patch01.exe` fixed. Live pipeline Refs `InstallPatch` on every run. Fixed only in Part 6. |

---

## 1. Node Properties (pipeline / WatchItem)

Existing section stays as it is, renamed **PRODUCT BUILD**:
Build number field · Drop location field · Build base path · Browse Build · Save Build to All Pipelines.

New checkbox under it: **[ ] Install a patch on top of the product build**

When ticked, a new section **PATCH BUILD** appears (hidden when unticked; values are kept, not deleted):

| Field | Default | Meaning |
|---|---|---|
| Patch list field | `_PatchBuilds` | trigger-file / parameter key holding the ordered patch folder names (`;`-separated) |
| Patch base path | `\\DevTFSBldoaksp\REPL\Ado\SP-Patch\` | where patch builds are listed |
| **Browse Patch** | | folder picker at the patch base path; picks one (default) or several, reorderable |
| **Save Patch to All Pipelines** | | same as Save Build, for `_PatchBuilds` (see 4) |
| Current patches (read-only) | | each patch with its installer, release and source (Pipeline / GlobalVars / Trigger) |

Browse Patch writes only `_PatchBuilds`; Browse Build writes only product keys. Neither writes the other's keys.

## 2. XML (WatchItem attributes, all optional; missing = today's behaviour)

```xml
<WatchItem ... BuildNumberField="_BuildNumber" DropLocationField="_DropLocation" BuildBasePath="\\...\SP-2023-R2-SP2\"
           PatchEnabled="true"
           PatchBuildsField="_PatchBuilds"
           PatchBuildBasePath="\\DevTFSBldoaksp\REPL\Ado\SP-Patch\">
```
Attributes are written only when set, so a WatchList without them saves byte-identical.
Unticking keeps `PatchBuildsField` / `PatchBuildBasePath` and writes `PatchEnabled="false"`.

## 3. Steps that run only when a patch is selected

New optional attribute on `ActionGroup` and `Ref`: `RunWhen`.

| Value | Behaviour |
|---|---|
| (absent) | runs as today |
| `EachPatch` | runs once per selected patch, in list order. Per-patch tokens are set for that pass only. Results, log and mail label each pass "Patch k/N - <folder>". |
| `AnyPatch` | runs once, only when at least one patch is selected |

No patch selected (PatchEnabled false or `_PatchBuilds` empty) -> both are **skipped** with reason
"patch not selected" (tree, log, mail), through the existing skip gate. An unknown value is a load error,
not a silent "always".

```xml
<ActionGroup Tag="Run stages (stop on first failure)" ExecutionType="Sequential">
  <Ref TemplateID="RevertSanity" />
  <Ref TemplateID="PrepSanity" />
  <Ref TemplateID="InstallSanity" />
  <Ref TemplateID="InstallPatch" RunWhen="EachPatch" />
  <Ref TemplateID="SmokeSanity" />
</ActionGroup>
```
Per-patch group inside `InstallPatch`, per agent: **install -> restart -> wait for the agent**. The restart is a
visible, skippable step in the template; the controller never restarts on its own.

Installer arguments: `"[_PatchDropLocation]" "[_PatchSetup]" "[_PatchResponse]"` (BuildRoot / SetupExe /
ResponseFolder). Exit code **3010 counts as success** and is logged and mailed as "installed - restart needed".

Node Properties for a Ref / ActionGroup gets a choice **Run: always / once per patch / once if any patch**.

## 4. Where values are saved (same rules as product build)
- Save from Node Properties -> the pipeline's entry in its pipeline config (`pipelines` section), key
  `_PatchBuilds`.
- **Save Patch to All Pipelines** -> GlobalVariables.json `_PatchBuilds`, applied only to pipelines of the **same
  release** that have **PatchEnabled**; pipelines with their own patch entry are listed as "not changed".
  The Global Variables release guard (today `_BuildNumber` / `_DropLocation` / `_ReleaseName`) is extended to
  `_PatchBuilds`, so an SP2023 patch can never reach an SP2026 pipeline.
- Precedence is the same as for the product build (including the new rule: pipeline entry beats GlobalVars).
- Trigger file may contain both product and patch keys; trigger values win, as today.
- Patch-only trigger file (e.g. `PatchE2E.txt`) with only patch keys: product build comes from the pipeline
  entry / GlobalVars.
- `_PatchInstaller` and `_PatchResponse` stay in the pipeline config (Global or Profile), like `_Installer`.
  `_PatchSetup` is no longer configured: it is read from each patch folder.

## 5. Pre-flight checks (when PatchEnabled)
| Check | Result if wrong |
|---|---|
| `_PatchBuilds` resolved and not empty | FAIL: "Patch selected but no patch build set - use Browse Patch" |
| Each patch folder exists and is readable by the service account (access denied reported as denied, not missing) | FAIL with the path |
| Each folder has exactly one `Deliverables\System Platform\*_Patch*.exe` | FAIL "no patch installer in <folder>"; FAIL if several (was WARN: the run refuses to guess, so pre-flight must agree) |
| Installer release (`<Release>_PatchNN.exe`) matches `_ReleaseName` | FAIL: "Patch is for <x>, pipeline release is <y>"; WARN if the name does not follow the pattern |
| Patch numbers ascending, no duplicates | WARN |
| `_PatchInstaller` resolved and exists on the controller copy source | FAIL |
| Patch path accidentally under the product base path, or product path under SP-Patch | WARN "product and patch look swapped" |
| Patch not ticked but `RunWhen` steps or `[_Patch*]` tokens used outside them | INFO "patch steps will be skipped" |

## 6. Run, mail, results, history
- New computed token `[_BuildLabel]`: `<BuildNumber>` or `<BuildNumber> + <patch>[, <patch>...]`.
- Per pass of an `EachPatch` step: "Patch k/N - <folder>" in the group path of every result.
- Default SendMail title/body show both builds when a patch is selected.
- Execution history and the dashboard show product build and patch for each run.
- Results folder naming stays `[_BuildNumber]` unless a step uses `[_BuildLabel]` (no silent change to paths).

## 7. Out of scope (separate)
Pipeline Builder recipe "Release + patch" · auto-detect newest patch · hard-coding the cumulative rule
(waiting for the release team).

---

## 8. Acceptance tests
1. Checkbox off: Node Properties shows only PRODUCT BUILD; XML has no patch attributes; behaviour unchanged.
2. Checkbox on: PATCH BUILD section shown; XML gets the three patch attributes; unticking hides the section and
   sets PatchEnabled="false" without deleting the other values.
3. Browse Patch sets only patch keys; Browse Build sets only product keys.
4. Save Patch to All Pipelines changes only same-release pipelines with PatchEnabled; others listed as not changed.
5. `RunWhen="EachPatch"` runs once per patch in order with that patch's tokens; `AnyPatch` runs once; both are
   skipped with reason when no patch is selected. Exit 3010 is success with "installed - restart needed".
6. Pre-flight: each check in section 5 fires with the right status, including release mismatch and swapped paths.
7. Trigger file with patch keys overrides saved patch values; patch-only trigger uses saved product build.
8. Mail and history show both builds; `[_BuildLabel]` resolves correctly with and without patch.
9. Existing WatchLists without patch attributes load, save and run exactly as before.
10. Same fields shown in the web client (view and run; editing follows the web edit plan).

---

## 9. Copilot prompt (paste after the code-audit ground rules)

```
Implement docs/features/PatchBuild/PatchBuild_Requirement.md. One part at a time; stop after each and report
what changed, test counts (controller / WebApi / WebClient) and anything found but not fixed.

Part 0 - Investigate: DONE 2026-11-20 (facts table at the top).

Part 1 - Model + XML: PatchEnabled, PatchBuildsField, PatchBuildBasePath on WatchItem; RunWhen
(EachPatch / AnyPatch) on ActionGroup / Ref. Round-trip load/save; old files unchanged. (Acceptance 1, 2, 9)
Part 2 - Execution: RunWhen skip with reason; EachPatch loop with per-patch tokens (never persisted);
"Patch k/N" group path; [_BuildLabel]; exit 3010 = success "installed - restart needed"; Global Variables
release guard covers _PatchBuilds. (Acceptance 5, 7, 8)
Part 3 - Node Properties (WPF): PRODUCT BUILD / checkbox / PATCH BUILD, Browse Patch (one or several,
reorder), Save Patch to All Pipelines, current patches with source; Run choice on Ref / ActionGroup.
Reuse MainViewModel.BuildBrowse - no copy-paste of logic. (Acceptance 3, 4)
Part 4 - Pre-flight checks from section 5 (shared by WPF, mail and web). (Acceptance 6)
Part 5 - Mail, history, dashboard and web client (view + run). (Acceptance 8, 10)
Part 6 - Live JVGR22: only after the new code is deployed and with explicit go-ahead. Back up WatchList.xml
and the pipeline configs first. Template args -> "[_PatchDropLocation]" "[_PatchSetup]" "[_PatchResponse]",
RunWhen="EachPatch" on InstallPatch, restart + agent wait per patch, remove the fixed _PatchSetup and the
share-root _PatchDropLocation.

Basic unit tests per part as agreed. Build / test with -c Release. Commit locally per part. Do not push or deploy.
Square brackets only for [_Tokens]. No secrets in tests or docs.
```
