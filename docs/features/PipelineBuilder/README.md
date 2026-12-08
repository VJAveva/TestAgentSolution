---
feature: PipelineBuilder
status: Implemented
owner: Vinodkumar Javvadi
code: [TestControllerGrpc.Core/PipelineBuilder, TestControllerGrpc.Core/PipelineAssistant, TestControllerGrpc.Core/Preflight/RuleIds.cs, TestController.Persistence/PipelineAssistant, TestControllerGrpc/ViewModels/PipelineBuilder/PipelineBuilderViewModel.cs, TestControllerGrpc/ViewModels/PipelineAssistant/PipelineAssistantViewModel.cs, TestControllerGrpc/Views/Dialogs/PipelineBuilderWindow.xaml, TestControllerGrpc/Views/Dialogs/PipelineAssistantWindow.xaml, TestController.WebClient/src/components/watchlist/PipelineAssistantModal.tsx, TestController.WebClient/src/stores/pipelineAssistantStore.ts, TestControllerGrpc/Services/PipelineBuilderFeatureExtensions.cs, TestController.Api/Controllers/PipelineBuilderController.cs, TestController.Api/Controllers/PipelineAssistantController.cs, TestController.WebApi/Services/PipelineBuilderForwardingMiddleware.cs, pipelines/recipes, pipelines/templates, pipelines/kb]
tests: [TestControllerGrpc.Tests/PipelineBuilder, TestControllerGrpc.Tests/PipelineAssistant, TestControllerGrpc.Tests/Preflight/Fleet10ValidateAllTests.cs, TestController.WebApi.Tests/PipelineBuilder, TestController.WebApi.Tests/PipelineAssistant]
last-verified: 2026-12-07
---

# Pipeline Builder

## What it does
- Guided authoring of a new pipeline (WatchItem) from a recipe in `pipelines/recipes` and XML templates in `pipelines/templates`. Four steps: Target, Recipe, Agents, Review.
- Previews the generated WatchItem and parameter config, validates tag, trigger and tokens, then writes a config file plus a WatchList **fragment**. The live WatchList is never edited and nothing runs; the user imports the fragment with the existing import option.
- Gated by the `Pipeline_Author` permission (Administrator) and the `PipelineBuilder` feature toggle. Every create writes an audit entry (`Pipeline_Author`, resource = tag, reason `pipeline-fragment-created`).

### Pipeline Assistant (Parts 1-5 done)
One sentence ("SP2026 five nodes with patch") becomes finished pipelines that Ref the Library templates and use the
release parameter file. Design: [PipelineAssistant_KnowledgeBase.md](PipelineAssistant_KnowledgeBase.md); behaviour
spec: [assistant-reference/pipeline_assistant.py](assistant-reference/pipeline_assistant.py) and
[assistant-reference/run_golden.py](assistant-reference/run_golden.py) from PipelineAssistant-Working.zip.
- Knowledge base `pipelines/kb/*.json` (pools, releases, blocks, vocabulary, defaults, rules), converted from the
  zip's `kb/*.yaml`. Changes against the zip: `tests` entries list templates (`warm` = WarmTestPrep, RDIUseCase,
  WarmUseCase, with `pipeline_mail: false` because those templates send the mail); WarmTests left the library;
  each release has `smoke` (default true).
- `KbLoader.Load` refuses a knowledge base that names an unknown template, pool, tests entry, role or rule id, one
  line per problem as `file line N: message`. `KbLiveCheck.Run` compares it with the live Library and each release's
  parameter file and profiles.
- Validate All findings carry a rule id (`PipelineProblem.RuleId`, `RuleIds`): TOKEN_RESOLVES, PATCH_BUILD_SET,
  NO_PLACEHOLDER, RELEASE_PATCH_SUPPORTED (patch for another release, or `_PatchInstaller` not set), TEMPLATE_EXISTS,
  TAG_UNIQUE (duplicate tag, trigger collision, tag longer than 36 characters), PARAM_FILE_EXISTS. The message stays free text.
- Engine (`PipelineAssistantEngine.Run`, a C# port of `pipeline_assistant.py`): `Understander` (slots, questions,
  difflib-style close matches in `Similarity`), `Assembler` (Refs in stage order; smoke skipped when the release has
  `smoke: false`), `ProposalValidator` (knowledge-base checks, then Validate All on a copy; only findings with a rule id
  are kept) and `ProposalApplier` (adds missing WatchItems before `<Templates>` and a pipeline entry to the release
  parameter file as one change set: every new text is built and parsed first, line endings and BOM are kept, nothing
  is written while a FAIL remains, and a failed write puts back what was already written).
- Backups: the WatchList through the editor's rolling `.bak-yyyyMMdd-HHmmss` (newest 10 kept), parameter files as
  `.bak-yyyyMMdd-HHmmss` like the parameter grid. Undo restores both, but only if neither file changed since the
  assistant wrote it (SHA-256 check). One undo: the last change set, held in memory, so a controller restart loses it
  (the backups stay on disk).
- `PipelineAssistantService` (controller app only) keeps each proposal for 30 minutes; Apply takes the proposal id and
  re-runs it against the current files, refusing when the result differs from what was shown. Apply and Undo refuse
  while the WPF editor has unsaved changes, because the file write reloads the WatchList. Each applied or undone tag is
  audited (`Pipeline_Author`, reasons `pipeline-assistant-applied` / `pipeline-assistant-undone`).
- Learning store `SqliteLearnStore` (`TestController.Persistence/PipelineAssistant`): tables `synonym`, `proposal`
  (one row per propose, question round or apply) and `first_run`.
  A word is learned after `defaults.json` `learning.promote_after` identical answers and never when answers
  contradict. It holds words, slots and tags only.
- `pipelines/kb/*.json` is copied to the build and publish output of both hosts (`pipelines\kb`).
- Golden tests (`TestControllerGrpc.Tests/PipelineAssistant/Golden`, trait `PipelineAssistantGolden`): the 17 zip
  requests plus the 6 extra checks, against `reference/*.xml`. All pass.

## How to use
- Pipeline Assistant, WPF: right-click the WatchList root > **Describe a Pipeline…** (hidden when the
  `PipelineAssistant` feature is off or the knowledge base did not load; disabled without `Pipeline_Author`).
  Web: WatchList toolbar **Describe** (Accept and Undo disabled without `Pipeline_Author`).
  Both: type one sentence, click a chip to answer a question, read the proposal card (summary per pipeline, problems
  in red or amber with the fix from `rules.json`, WatchItem XML collapsed), then **Accept**, **Edit** (back to the
  sentence), **Undo last** or **Cancel**. Accept writes the change set; the WatchList then reloads and Validate All
  re-checks it (WPF: quietly, badges in the tree; web: the Validate All window opens).
- Pipeline Assistant REST (controller app; the standalone WebApi forwards `/api/pipeline-assistant/*` to it). Needs
  `Pipeline_Author` and the `PipelineAssistant` feature (Features.json; missing = on). Apply and Undo are refused
  (403) for the web client in Default mode, as Builder Create is.
  - `POST /api/pipeline-assistant/propose` `{ "request": "SP2026 five nodes", "answers": { "pool": "..." } }` ->
    `proposalId` (null when there are questions), questions with chips, confirmations, notes, pipelines
    (`tag`, `summary`, `xml`), problems (`level`, `rule`, `pipeline`, `text`, `fix`), `canApply`, `canUndo`.
    Answers may be the chip labels: `Sanity (5 nodes)` is read as pool `Sanity`, `All releases` as every release.
  - `POST /api/pipeline-assistant/apply` `{ "proposalId": "..." }` -> `status`, `message`, `tags`, `canUndo`.
    200 Applied / NothingNew, 422 Blocked (FAIL problems), 404 expired, 409 stale or editor busy.
  - `POST /api/pipeline-assistant/undo` -> 200 Undone, 409 nothing to undo or a file changed since.
  - `GET  /api/pipeline-assistant/admin` -> `promoteAfter`, `words` (`phrase`, `slot`, `status` Learned / Candidate /
    Contradicted, `value`, `evidence`), `metrics` (below).
  - `POST /api/pipeline-assistant/admin/forget` `{ "phrase": "...", "slot": "pool" }` -> Revert (403 for the web
    client in Default mode; audited as `pipeline-assistant-word-reverted`, resource `slot:phrase`).
- Admin card. WPF: ribbon Admin > **Assistant**. Web: Admin > Features, below the switches. Learned words with their
  evidence (each answer, how often, first and last date) and **Revert**, plus:
  - questions per pipeline: questions asked on the way to each pipeline that was added;
  - edits after proposal: extra proposals shown before an Accept (0 = the first one was accepted);
  - first-run pass rate: added pipelines whose first run completed without a failed step, among those that ran;
  - request to accepted: middle value of the time from the first propose or question to Accept.
  The first run of each added pipeline is saved in `pipeline-assistant.db` when the run is archived (cancelled runs
  are skipped), so the rate survives restarts and the 50-run session history.
- WPF: tree context menu **New Pipeline…** (hidden when the `PipelineBuilder` feature is off).
- REST (served by the controller app; the standalone WebApi forwards `/api/pipeline-builder/*` to it):
  - `GET  /api/pipeline-builder/catalog` -> targets, recipes, agents with status, problems
  - `POST /api/pipeline-builder/preview` -> tag, trigger, `configJson`, `watchItemXml`, issues
  - `POST /api/pipeline-builder/validate` -> `canCreate`, blocking, informational, token review
  - `POST /api/pipeline-builder/create` -> written, config and fragment paths, issues (422 when blocked)
  - Body for the POSTs: `{ "targetId": "...", "recipeName": "...", "agentNames": ["..."] }`. Create rebuilds the preview on the server and never accepts a config from the client.
  - 403 without `Pipeline_Author` in Secured mode; 403 for web Create in Default mode; 404 when the feature is off or the host has no builder.
- Secret values (keys matching the parameter grid's list: password, secret, token, pwd, apikey, credential, connectionstring) are shown as `***` in every response. Values that are only token references, like `[_RcloudPassword]`, stay visible. Usernames such as `_RcloudUser` are not on that list and are shown. The files written on the server keep the real values.

## Config / files
- Recipes: `pipelines/recipes/*.json`; templates: `pipelines/templates/*.xml` (copied to the build output).
- Writes `<tag>-pipeline-config.json` beside the release config under `C:\TestControllerService\Parameters`, and `<tag>.watchitem.xml` under `PipelineBuilder:FragmentDir` (default `C:\TestControllerService\PipelineFragments`). Neither is ever overwritten: Create is refused if either exists.
- Other keys: `PipelineBuilder:ParametersRoot`, `PipelineBuilder:RecipesRoot`, `PipelineBuilder:TemplatesRoot`, `PipelineBuilder:TriggerRoot` (default `C:\Triggers`).
- Pipeline Assistant: `PipelineAssistant:KbRoot` (default `pipelines\kb` beside the exe),
  `PipelineAssistant:LearnStorePath` (default `C:\TestControllerService\Data\pipeline-assistant.db`). It writes to the
  `VocabularyFile` WatchList and `PipelineBuilder:ParametersRoot`. A knowledge base that fails to load is logged and
  the API answers 404.

## How to test
```powershell
dotnet test TestControllerGrpc.Tests --filter "FullyQualifiedName~PipelineBuilder"
dotnet test TestController.WebApi.Tests --filter "FullyQualifiedName~PipelineBuilderEndpointTests"
dotnet test TestControllerGrpc.Tests -c Release --filter "FullyQualifiedName~PipelineAssistant|FullyQualifiedName~Fleet10"
```
`TestControllerGrpc.Tests/Fixtures/Fleet10` was refreshed from the JVGR22 WatchList and release files on 2026-12-07
(10 fleet pipelines and the 12 templates they use; secret values replaced by `(fixture - not a real password)`).

## Known gaps
- Pipeline Assistant: the optional LLM slot parser is not built. The WPF
  unsaved-edits guard and the re-check after the reload are wired in `MainViewModel` without tests of their own (the
  view model is too heavy to build in a test); the window XAML has no load test. Accept writes the file and the tree
  follows through the file watcher, so the tree's own Ctrl+Z history is cleared; Undo last is the way back.
- Live JVGR22 WatchList differs from the reference (not changed): SmokeSanity missing in SP2023R2SP2-Five Nodes,
  SP2023R2SP2P01-Five Nodes and SP2026-Five Nodes; SP2023R2SP2-Five Nodes mail body lacks the Drop Location line;
  only SP2026P01-Five Nodes sets `PatchBuildBasePath`.
- React wizard (plan phase A2) is not built yet; the endpoints above are its backend.
- Step editing is out of scope for the Builder; it comes later through the XML editor's "Ask to change" ([../XmlEditor/prompts/Prompt_XmlEditor_Intelligence.md](../XmlEditor/prompts/Prompt_XmlEditor_Intelligence.md) Part 2).
- Masking is by key/attribute NAME. A password typed into a free-text field such as `Parameters` cannot be detected; use `SecretEnv` or a `[_Token]`.

## Links
- [PipelineBuilder_Requirement.md](PipelineBuilder_Requirement.md), [WatchItemBuilder_Implementation_Spec.md](WatchItemBuilder_Implementation_Spec.md), [INSTALL-PLAN-FEASIBILITY.md](INSTALL-PLAN-FEASIBILITY.md)
- Plan: [../FleetMaintenance/Action_Plan_GoldenImage_ReactBuilder.md](../FleetMaintenance/Action_Plan_GoldenImage_ReactBuilder.md)
- Prompt: [prompts/PipelineBuilder_Copilot_Prompt.md](prompts/PipelineBuilder_Copilot_Prompt.md), [prompts/Prompt_PipelineAssistant_CSharp.md](prompts/Prompt_PipelineAssistant_CSharp.md)
