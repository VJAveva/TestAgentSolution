---
feature: PipelineBuilder
status: Implemented
owner: Vinodkumar Javvadi
code: [TestControllerGrpc.Core/PipelineBuilder, TestControllerGrpc.Core/PipelineAssistant, TestControllerGrpc.Core/Preflight/RuleIds.cs, TestController.Persistence/PipelineAssistant, TestControllerGrpc/ViewModels/PipelineBuilder/PipelineBuilderViewModel.cs, TestControllerGrpc/Views/Dialogs/PipelineBuilderWindow.xaml, TestControllerGrpc/Services/PipelineBuilderFeatureExtensions.cs, TestController.Api/Controllers/PipelineBuilderController.cs, TestController.WebApi/Services/PipelineBuilderForwardingMiddleware.cs, pipelines/recipes, pipelines/templates, pipelines/kb]
tests: [TestControllerGrpc.Tests/PipelineBuilder, TestControllerGrpc.Tests/PipelineAssistant, TestControllerGrpc.Tests/Preflight/Fleet10ValidateAllTests.cs, TestController.WebApi.Tests/PipelineBuilder]
last-verified: 2026-12-07
---

# Pipeline Builder

## What it does
- Guided authoring of a new pipeline (WatchItem) from a recipe in `pipelines/recipes` and XML templates in `pipelines/templates`. Four steps: Target, Recipe, Agents, Review.
- Previews the generated WatchItem and parameter config, validates tag, trigger and tokens, then writes a config file plus a WatchList **fragment**. The live WatchList is never edited and nothing runs; the user imports the fragment with the existing import option.
- Gated by the `Pipeline_Author` permission (Administrator) and the `PipelineBuilder` feature toggle. Every create writes an audit entry (`Pipeline_Author`, resource = tag, reason `pipeline-fragment-created`).

### Pipeline Assistant (in progress: Parts 1-2 of 5 done)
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
  parameter file; each changed file is backed up as `.bak-yyyyMMdd_HHmmss`; nothing is written while a FAIL remains
  unless forced).
- Learning store `SqliteLearnStore` (`TestController.Persistence/PipelineAssistant`): tables `synonym` and `proposal`.
  A word is learned after `defaults.json` `learning.promote_after` identical answers and never when answers
  contradict. It holds words, slots and tags only.
- `pipelines/kb/*.json` is copied to the build and publish output of both hosts (`pipelines\kb`).
- Golden tests (`TestControllerGrpc.Tests/PipelineAssistant/Golden`, trait `PipelineAssistantGolden`): the 17 zip
  requests plus the 6 extra checks, against `reference/*.xml`. All pass.

## How to use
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

## How to test
```powershell
dotnet test TestControllerGrpc.Tests --filter "FullyQualifiedName~PipelineBuilder"
dotnet test TestController.WebApi.Tests --filter "FullyQualifiedName~PipelineBuilderEndpointTests"
dotnet test TestControllerGrpc.Tests -c Release --filter "FullyQualifiedName~PipelineAssistant|FullyQualifiedName~Fleet10"
```
`TestControllerGrpc.Tests/Fixtures/Fleet10` was refreshed from the JVGR22 WatchList and release files on 2026-12-07
(10 fleet pipelines and the 12 templates they use; secret values replaced by `(fixture - not a real password)`).

## Known gaps
- Pipeline Assistant: editor integration with one undo and the API (Part 3), the learning-store Admin card (Part 4)
  and the optional LLM slot parser (Part 5) are not done. Nothing calls the engine yet outside the tests.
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
