# Prompt — New feature: "Validate All Pipelines" (token resolution check for every pipeline at once)

> Paste the code-audit ground rules first. One part at a time; stop after each.
> Basic unit tests per part. Build/test with -c Release. Do not push or deploy.

## What the user gets
One button checks **every pipeline** in the WatchList and shows one table: which pipelines are ready, and for the
ones that are not, exactly which token is missing, in which step, and where its value should come from.
It never runs anything, never touches agents, never changes files.

```
Validate All Pipelines            10 pipelines - 8 ready - 1 warning - 1 blocked        [Re-check] [Copy] [Save report]
STATUS  PIPELINE                   PARAMETER FILE / PROFILE                 PROBLEMS
OK      SP2023R2SP2-Five Nodes     SP2023R2SP2-pipeline-config.json/Sanity  -
FAIL    SP2026P01-Five Nodes       SP2026-pipeline-config.json/Sanity       [_PatchDropLocation] empty - used by 'Install patch on jvgr1' (+4)
WARN    SP2026-WARM Setup          SP2026-pipeline-config.json/Warm         [_DropLocation] doubled backslash
```
Click a row -> expands to every token used by that pipeline: token | resolved value (secrets masked) |
source layer | used by (step names). Double-click a problem -> opens that pipeline at that step.

---

## Part 0 - Investigate (no changes)
```
Investigate what exists for this feature. Do not change code. Report with file:line:
1. The pre-flight engine: which checks are "static" (need only WatchList + parameter files: token resolution,
   Initialize file/profile, Ref targets, structure, bracket text, doubled backslashes, release match, patch keys)
   and which are "live" (agents online, disk, network paths, files on agents).
2. The single token resolver (after the token-resolution fix): can it resolve a pipeline without a run
   (no trigger file)? How are _BuildNumber / _DropLocation handled when no trigger exists?
3. How pre-flight results are shown in WPF and web, and whether the dialog can show many pipelines.
4. Whether a command-line entry point exists for the controller (for a dry-run / deploy check).
Propose the design and order. Stop.
```

## Part 1 - Core: ValidateAll service (one engine, no second rule set)
```
Add IPipelineValidator.ValidateAll(watchList, mode) in Core, reusing the pre-flight checks and the one token resolver.
- Mode Quick (default): static checks only - fast, no network. Mode Full: static + the live checks pre-flight
  already has (paths exist, agents online, disk). Full runs pipelines in parallel with a limit and a timeout per check.
- For each pipeline: status (OK / WARN / FAIL), parameter file + profile, and per token:
  name, resolved value (secrets masked), source layer, steps that use it (including inside every Ref).
- Problems to report (each with the step name that uses it):
  unresolved token; empty value; token whose value contains another unresolved token; Initialize file missing /
  invalid JSON (one error, not one per token) / unknown or empty profile; Ref to a missing template;
  pipeline entry missing (Info only); bracket text that is not a token (WARN); doubled backslash inside a path
  (WARN); release in the file != release in the pipeline name (WARN); patch pipeline (PatchEnabled) with no
  patch build (FAIL); agent in a step that is not in the profile's _AgentsGroup (WARN);
  duplicate trigger Path+Filter between pipelines (FAIL); duplicate pipeline Tag (FAIL).
- Without a trigger file, _BuildNumber / _DropLocation come from the saved layers; say "no trigger - using saved build".
- Never print secret values; never write any file; never contact agents in Quick mode.
Basic unit tests: all OK; unresolved token names its step; bad JSON = one error; profile missing; Ref missing;
patch pipeline without patch; secrets masked; duplicate trigger.
```

## Part 2 - WPF
```
1. Toolbar button "Validate All" + root/empty-space context menu item "Validate All Pipelines..." (Quick).
   Shift+click or a checkbox in the window = Full.
2. Results window: summary line, filter chips (All / Fail / Warn / OK), table as above, expandable token rows,
   double-click problem -> select that pipeline and step in the tree. Re-check, Copy (plain text), Save report (.md).
3. Run Quick automatically after: WatchList import, Apply Changes on a pipeline, parameter file Reload.
   Show a small badge on each pipeline in the tree (red / amber) from the last result; tooltip lists problems.
4. Theme brushes only; keyboard access; AutomationProperties.Name.
Basic tests: window opens (smoke); badge set from result; double-click navigates.
```

## Part 3 - Web + API
```
GET /api/pipelines/validate?mode=quick|full -> the same result model (secrets masked).
Same permission as viewing pipelines; Full mode needs trigger permission (it touches the network).
Web client: "Validate all" button on the pipelines page with the same table and filters.
Basic tests: endpoint returns same result as Core for a sample WatchList; secrets never in the response.
```

## Part 4 - Command line (use before every deploy)
```
Add a dry-run validator usable from the deploy script, e.g.:
  TestControllerGrpc.exe --validate-all --watchlist <path> --parameters <folder> [--full] [--report out.md]
Exit code 0 = all OK, 1 = warnings only, 2 = any FAIL. Prints the summary table.
Hook it into the deploy dry run: block deploy on exit code 2.
Update docs/features/ValidateAll/README.md and the deploy guide.
Basic tests: exit codes for OK / WARN / FAIL samples.
```

## Acceptance
1. With the Fleet-10-Pipelines files: all 10 rows shown; SP2026P01 pipelines FAIL until a patch is set; others OK.
2. Removing a key from a release file turns every pipeline that uses it FAIL, naming the steps.
3. Quick mode finishes in under 2 seconds for 10 pipelines and makes no network calls.
4. Results in WPF, web and command line are identical for the same files.
5. No secret value appears anywhere (window, copy, report, API, console).
