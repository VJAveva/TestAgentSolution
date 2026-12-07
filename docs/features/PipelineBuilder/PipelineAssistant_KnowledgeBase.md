# Pipeline Assistant — Knowledge Base, Algorithm and Learning Loop

**Goal:** a user types (or picks) what they want — *"SP2026 patch P01 on the five sanity nodes, run smoke, mail the team"* —
and the WatchList editor proposes a complete, valid pipeline in one step. Every accepted, edited or failed proposal
teaches the assistant, so it asks fewer questions and needs fewer fixes over time.

**Principle:** the knowledge base decides, the builder assembles, the validator checks. An AI model (optional) only
turns free text into slots; it never writes XML and never bypasses the validator.

```
 user request ──► 1 Understand ──► 2 Fill slots ──► 3 Pick recipe ──► 4 Assemble ──► 5 Validate ──► 6 Propose (diff)
      ▲              (vocabulary)    (defaults,        (scores)          (templates,     (Validate All,    accept / edit /
      │                              ask only gaps)                       tokens)          pre-flight)       reject
      │                                                                                                         │
      └──────────────────────────── 8 Learn  ◄──────────── 7 Record (proposal, edits, run outcome) ◄────────────┘
```

---

## Part A — The knowledge base

Stored in the repo as versioned files under `kb/` (reviewed like code) plus a learned store in SQLite
(`Data\pipeline-assistant.db`, same folder rules as `run-history.db`). Facts that already live in the system are
**read live, never copied** (agents, profiles, templates, parameter files).

| # | KB section | Source | Example content |
|---|---|---|---|
| A1 | Fleet | live: agent registry + profiles in each release file | pools, roles, online state |
| A2 | Releases | `kb/releases.yaml` + parameter files | name, build share, patch share, param file |
| A3 | Building blocks | live: Library templates + `kb/blocks.yaml` metadata | what a template does, inputs, order rules |
| A4 | Recipes | `kb/recipes.yaml` (+ learned weights) | intent → ordered blocks |
| A5 | Rules | `kb/rules.yaml` = same rules as validator / pre-flight | must / must-not, with the incident behind it |
| A6 | Vocabulary | `kb/vocabulary.yaml` (+ learned synonyms) | words → slot values |
| A7 | Defaults | `kb/defaults.yaml` (+ learned) | timeouts, mail, naming |
| A8 | Examples | learned store | request → accepted ChangeSet → run result |
| A9 | Lessons | `kb/lessons.md` | incident → rule it created |

### A1 Fleet (read live; seed shown for reference)
```yaml
pools:
  Sanity:  # profile "Sanity" in every release file
    agents: [jvgr1, jvgr2, jvhist, jvkpri, jvkbak]
    roles:  {jvgr1: GR1, jvgr2: GR2, jvhist: Historian, jvkpri: RedundancyPrimary, jvkbak: RedundancyBackup}
    order:  "jvgr1 first; then jvkpri+jvkbak in parallel; jvgr2 and jvhist in parallel with GR1 branch"
  Warm:
    agents: [warmgr, warmpri, warmbak, warmhist]
    roles:  {warmgr: GR, warmpri: RedundancyPrimary, warmbak: RedundancyBackup, warmhist: Historian}
    order:  "warmgr first; then pri, bak, hist in parallel"
controller: JVGR22
```

### A2 Releases
```yaml
- name: SP2023R2SP2
  build_share: \\DevTFSBldoaksp\REPL\Ado\SP-2023-R2-SP2\
  patch_share: \\DevTFSBldoaksp\REPL\Ado\SP-Patch\
  param_file:  C:\TestControllerService\Parameters\SP2023R2SP2\SP2023R2SP2-pipeline-config.json
  trigger_dir: C:\Triggers\SP2023R2SP2\
  patch_name_pattern: "<Release>_PatchNN.exe in Deliverables\\System Platform"
- name: SP2026
  build_share: \\DevTFSBldoaksp\REPL\Ado\SP\
  patch_share: \\DevTFSBldoaksp\REPL\Ado\SP-Patch\
  param_file:  C:\TestControllerService\Parameters\SP2026\SP2026-pipeline-config.json
  trigger_dir: C:\Triggers\SP2026\
- name: SP2026R2
  build_share: \\DevTFSBldoaksp\REPL\Ado\SP\
  param_file:  C:\TestControllerService\Parameters\SP2026R2\SP2026R2-pipeline-config.json
  trigger_dir: C:\Triggers\SP2026R2\
convention: "one parameter file per release; profiles Sanity and Warm; per-pipeline entries under pipelines"
```

### A3 Building blocks (metadata next to the Library templates)
```yaml
RevertSanity:      {stage: revert,  pool: Sanity, needs: [_Agent1.._Agent5, _RcloudUser, _RcloudPassword], secret_env: true, typical_min: 6}
RevertWarm:        {stage: revert,  pool: Warm,   needs: [_Agent1.._Agent4, _RcloudUser, _RcloudPassword], secret_env: true, typical_min: 6}
PrepSanity:        {stage: prepare, pool: Sanity, needs: [_ControllerName, _SetupFolder, _BinariesFolder, _InstallFolder, _ReleaseName], typical_min: 4}
PrepWarm:          {stage: prepare, pool: Warm,   needs: same as PrepSanity, typical_min: 4}
InstallSanity:     {stage: install, pool: Sanity, needs: [_Installer, _DropLocation, _Response], typical_min: 35, restarts: true}
InstallWarm:       {stage: install, pool: Warm,   needs: same, typical_min: 40, restarts: true}
InstallPatchSanity:{stage: patch,   pool: Sanity, needs: [_PatchInstaller, _PatchDropLocation, _PatchSetup, _PatchResponse], run_when: EachPatch}
InstallPatchWarm:  {stage: patch,   pool: Warm,   needs: same, run_when: EachPatch}
SmokeSanity:       {stage: tests,   pool: Sanity, needs: [_BuildNumber, _ControllerName], typical_min: 60}
WarmTestPrep:      {stage: test-prep, pool: Warm, needs: [_WarmRDIFolder]}
RDIUseCase:        {stage: tests+publish+mail, pool: Warm, needs: [_WarmRDIFolder, _EmailCheck], typical_min: 120}
WarmUseCase:       {stage: tests+publish+mail, pool: Warm, needs: [_WarmRDIFolder, _EmailCheck], typical_min: 240}
stage_order: [revert, prepare, install, patch, test-prep, tests, publish, mail]
```

### A4 Recipes
```yaml
- id: install-only          {pool: any,    blocks: [Revert*, Prep*, Install*],                         mail: pipeline}
- id: sanity-smoke          {pool: Sanity, blocks: [RevertSanity, PrepSanity, InstallSanity, SmokeSanity], mail: pipeline}
- id: sanity-patch-smoke    {pool: Sanity, blocks: [..., InstallSanity, InstallPatchSanity, SmokeSanity], patch: true}
- id: warm-setup-tests      {pool: Warm,   blocks: [RevertWarm, PrepWarm, InstallWarm, WarmTestPrep, RDIUseCase, WarmUseCase], mail: in-use-cases}
- id: warm-patch-tests      {pool: Warm,   blocks: [..., InstallWarm, InstallPatchWarm, WarmTestPrep, RDIUseCase, WarmUseCase], patch: true}
- id: warm-tests-only       {pool: Warm,   blocks: [WarmTestPrep, RDIUseCase, WarmUseCase]}
- id: single-node-install   {pool: Single, blocks: [Install (single agent)]}
naming: "<Release>[P01]-Five Nodes | <Release>[P01]-WARM Setup"   # release parsed as text before '-', minus trailing Pnn
trigger_filter: "FiveNodes[P01].txt | WarmSetup[P01].txt"
```

### A5 Rules (one source: the validator and pre-flight; listed here so the assistant plans with them)
| Rule | Why (incident) |
|---|---|
| Square brackets only for `[_Tokens]` | `[PASS]`/`[FAIL]` text was read as tokens |
| Every token used must resolve from the chosen file + profile + pipeline entry | Fleet-10 validation |
| Credentials only via SecretEnv; never in Parameters / logs | plain-text rCloud passwords |
| Placeholder values (`<...>`) are a FAIL | revert failed "Unauthorized" |
| Quote any path that can contain spaces | patch path "System Platform ..." split |
| JSON backslashes: `\\\\server\\share\\...` | doubled-backslash warnings |
| Revert → settle 4 min → prepare | agents not ready after revert |
| GR node installs first; redundancy pair after GR | redundancy setup order |
| Install: monitor limit 50, step Timeout 4500 s, two-phase progress | 30-min false timeouts (jvhist, jvkpri, warmgr) |
| Patch steps `RunWhen="EachPatch"`, PatchEnabled pipeline, patch matches release by installer name | patch design |
| Stages in "Run stages (stop on first failure)"; mail outside it so it always sends | mail must report failures |
| One parameter file per release; pipeline entry beats GlobalVars | GlobalVars overrode builds |
| Unique Tag (≤36 chars), unique trigger Path+Filter | duplicate triggers |
| Publish results with robocopy `/R:2 /W:5`, exit ≥ 8 = fail; TRX copied for Results viewer | publish redesign |
| Release name in pipeline must equal `_ReleaseName` exactly (SP2026 ≠ SP2026R2) | substring bug |
| Never install Windows updates; reboot only idle agents not held by a pipeline | fleet safety |

### A6 Vocabulary (seed; learned synonyms are added with counts)
```yaml
pool:    {Sanity: [sanity, five nodes, 5 nodes, jv pool, smoke pool], Warm: [warm, warm pool, redundancy pool, wrm]}
release: {SP2023R2SP2: [2023 r2 sp2, sp2023r2sp2, 23r2sp2], SP2026: [2026, sp26, sp2026], SP2026R2: [2026 r2, sp26r2, main]}
patch:   {true: [patch, p01, hotfix, with patch, on top], false: [release only, base only, no patch]}
stages:  {tests: [smoke, run tests, automation, rdi, warm tests], install-only: [install only, just install, no tests]}
mail:    {team: [mail team, notify, email]}
```

### A7 Defaults (learned values replace these once proven)
```yaml
mail: {to: "[_EmailCheck]", from: "wwApps@invensys.com", subject: "<Pipeline> - [_BuildNumber]"}
timeouts: {revert: 900, prepare: 900, install: 4500, patch: 7200, smoke: 7200, rdi: 14400, warm: 43200}
poll: {short: 5000, long: 30000}
```

### A8 Examples / A9 Lessons
Every proposal is stored: request text, slots, recipe, generated ChangeSet, user edits, final XML hash, run results.
Lessons file links each rule in A5 to the run or bug that produced it (dated), so a new rule is never "magic".

---

## Part B — The algorithm (deterministic first)

1. **Understand.** Normalise the text; match vocabulary (exact, then fuzzy ≥ 0.85); extract release, pool,
   patch (+ patch build if given), stages, tests, mail, trigger. Optional LLM tier: returns *only* slot JSON with
   confidence; low confidence → treated as missing.
2. **Fill slots.** Required: release, pool, recipe intent. Fill from: explicit text → current context (selected
   pipeline / release in the editor) → learned defaults → KB defaults. Ask **one** combined question only for
   slots still missing, with chips built from the KB (e.g. "Which release? SP2023R2SP2 · SP2026 · SP2026R2").
3. **Pick recipe.** Score = vocabulary match + slot fit + learned acceptance rate (A8) for similar requests.
   Show the top recipe; offer the runner-up only if within 10%.
4. **Assemble.** Build a ChangeSet (never raw XML): WatchItem (name/trigger from naming rules), Initialize
   (release file + profile), Run-stages group with block Refs in `stage_order`, patch flags, mail, pipeline entry
   in the release file if needed. Reuse existing templates; create none unless the user asks.
5. **Validate.** Run Validate All (Quick) + pre-flight static checks on the proposal applied to a copy.
   Auto-fix only rule-backed issues (e.g. quote a path), each listed; anything else becomes a visible problem.
6. **Propose.** Editor shows: plain summary ("Revert → Prepare → Install → Patch P01 → Smoke on 5 Sanity nodes,
   mail team"), expected duration (from run-history), problems, per-change diff. Accept applies as one undoable edit.
7. **Record.** Store request, slots, recipe, ChangeSet, edits made before/after accept, and later the run outcome.
8. **Learn** (Part C).

---

## Part C — How it learns (safe, explainable)

| Signal | What it updates | Promotion rule |
|---|---|---|
| User picks a chip for a missing slot after typing word X | vocabulary: X → value | promote after 3 consistent picks, 0 contradictions |
| User edits the proposal the same way (e.g. timeout 4500 → 5400 for install on Warm) | defaults per recipe/pool | promote after 3 same edits; show "learned" badge |
| User rejects recipe A and builds B for similar text | recipe weights | +/- acceptance rate per recipe per intent |
| Run outcome (pass/fail, durations) per block | expected duration, timeout suggestion (p95 × 1.3), risk note | after 5 runs |
| Repeated validator problem on proposals | candidate new auto-fix rule | **admin review required** |
| Same request repeated | one-click "recreate like last time" | immediate |

Guard rails:
- Learned items are versioned, show their evidence ("seen 4 times by 2 users"), and can be reverted in Admin.
- Never learn secrets, passwords or machine-specific paths from parameter values; only names and structure.
- Rules (A5) are never learned automatically — only proposed to an admin.
- Per-team scope (Features.json TeamName) so one team's habits do not change another's.

**"More efficient" is measured** (shown on an Admin card): questions asked per pipeline, edits after proposal,
first-run pass rate, time from request to accepted pipeline. Target: ≤1 question, ≤1 edit, ≥90% first-run pass.

---

## Part D — Integration points (reuse what exists)

| Existing piece | Used for |
|---|---|
| Pipeline Builder recipes + `PipelineBuilderService` (Preview/Validate/Save) | step 4 assembly backend |
| XML editor "Ask to change" (`IWatchListAssistant`, ChangeSet, diff, one undo) | step 6 UI and apply |
| Validate All / pre-flight / single token resolver | step 5 |
| run-history.db (durations) | expected time, timeout learning |
| RBAC (Pipeline_Author / Pipeline_Edit / Template_Edit) | who can create / save |
| Features.json | `PipelineAssistant` feature switch, per-team KB scope |

---

## Part E — Copilot prompt (paste after the code-audit ground rules; one part at a time)

```
Implement docs/features/PipelineAssistant/PipelineAssistant_KnowledgeBase.md. Stop after each part and report.

Part 0 - Investigate (no changes): what of PipelineBuilderService, recipes, IWatchListAssistant/ChangeSet,
Validate All, run-history and RBAC exists (file:line); gaps vs Parts A-D; propose file formats and order. Stop.

Part 1 - KB files + loader: kb/releases.yaml, blocks.yaml, recipes.yaml, rules.yaml (references validator rule ids),
vocabulary.yaml, defaults.yaml, lessons.md seeded from Part A. KbLoader validates them at startup (unknown
template / token / pool = error naming the line). Live facts (agents, profiles, templates, param files) read
from existing services, not copied. Tests: seed loads; bad reference reported.

Part 2 - Deterministic assistant: Understand (vocabulary + fuzzy), slot filling with one combined question,
recipe scoring, assembly to ChangeSet, validation on a copy, plain summary + expected duration.
Acceptance: the 10 Fleet pipelines (Five Nodes / WARM Setup, with and without P01, 3 releases) are each produced
from a one-line request with 0 validator errors and match the reference XML structurally.

Part 3 - Editor integration: "Create pipeline from description" in the WatchList editor and Pipeline Builder;
chips for missing slots; diff; Accept = one undoable edit; RBAC + feature switch enforced on the server.

Part 4 - Learning store (SQLite, Data\pipeline-assistant.db): record proposals, edits, outcomes; promotion rules
from Part C; Admin page listing learned items with evidence, revert, and the efficiency metrics.
Tests: 3 consistent chip picks promote a synonym; contradiction blocks it; secrets never stored; revert works.

Part 5 - Optional LLM slot parser behind the same interface (only if an LLM client is configured): returns slot
JSON with confidence, gets KB vocabulary/recipes/rules as context, never XML, never secrets.

Basic unit tests per part; Release build; do not push or deploy. Square brackets only for [_Tokens].
```
