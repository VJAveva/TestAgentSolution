# Copilot prompt — Pipeline Assistant in TestAgentSolution (C#)

Paste after the code-audit ground rules. One part at a time; stop and report after each.

```
Implement the Pipeline Assistant. The working reference is in docs/features/PipelineAssistant/:
  kb/*.yaml                     knowledge base (pools, releases, blocks, vocabulary, defaults, rules)
  engine/pipeline_assistant.py  reference engine - the behaviour to reproduce in C#
  golden/requests.yaml          17 one-line requests -> expected pipelines / questions / problems
  golden/reference/*.xml        the hand-built pipelines the output must equal structurally
  golden/run_golden.py          23 checks (all pass on the reference engine)
Design background: PipelineAssistant_KnowledgeBase.md (Parts A-D).
The C# version is DONE when the same golden files pass in xUnit. Do not change the golden files to make tests pass.

Part 0 - Investigate (no changes). Report with file:line:
  - where WatchList XML is loaded/saved (with backup), the Library templates, Validate All and its rule ids,
    the single token resolver, the agent registry, RBAC roles, Features.json, run-history.db location.
  - map each rule id in kb/rules.yaml to the existing validator rule (or "missing").
  - propose project/folder names and say what you will reuse vs add. Stop.

Part 1 - Golden tests first (they must fail now). New test project TestAgent.PipelineAssistant.Tests:
  data-driven xUnit over golden/requests.yaml; structural XML compare (element, attributes, child order) against
  golden/reference; same extra checks as run_golden.py (FIX1, placeholder, apply twice, learn, contradiction).
  Copy kb/ and golden/ into the repo unchanged. Stop.

Part 2 - Engine (class library TestAgent.PipelineAssistant, no UI):
  KbLoader (YamlDotNet; startup error naming file + key for unknown pool/template),
  Understander (release aliases longest-first with attached Pnn, patch words both/with/without, pool words,
  learned synonyms, exact + fuzzy agent names >= 0.85 with "did you mean", tests words, pool default tests),
  Questions (all gaps in ONE combined question with chips), Assembler (WatchItem exactly as reference engine),
  Validator adapter -> call the EXISTING Validate All on a copy with the proposal applied; keep rule ids.
  Live facts (agents, profiles, Library, param files) come from existing services, kb/ only seeds them.
  Gate: all golden tests pass. Stop.

Part 3 - Apply + learning:
  Apply = one change set through the existing WatchList save (backup) + parameter file entry insert that keeps
  every other line byte-for-byte (passwords untouched); JSON must still parse or nothing is written;
  FAIL problems block apply; existing Tag = skip with WARN. Undo = restore that backup.
  LearnStore SQLite Data\pipeline-assistant.db: synonyms (promote after 3, contradiction blocks), proposals,
  accepted flag, problem count, run outcome (from run-history later). Never store values, paths or secrets.
  "same as last time" reuses the last accepted slots. Gate: golden + new unit tests pass. Stop.

Part 4 - API + UI:
  WebApi: POST /api/pipeline-assistant/propose {request, answers} -> {questions, confirmations, pipelines
  [tag, summary, xml], problems}; POST /apply {proposalId}. RBAC Pipeline_Author; feature switch
  PipelineAssistant in Features.json; enforced on the server.
  WPF WatchList editor and React web client: one text box "Describe the pipeline", chips for questions,
  proposal card (plain summary per pipeline, problems in red with the fix text, XML diff collapsed),
  buttons Accept / Edit / Cancel. Accept = one undoable edit, then the app runs Validate All automatically.
  Stop.

Part 5 - Admin card: learned items with evidence and Revert; metrics: questions per pipeline, edits after
  proposal, first-run pass rate, request-to-accepted time. Stop.

Rules: basic unit tests per part; Release build green; no push, no deploy to JVGR22 without my OK;
credentials never in code, logs, tests or KB; square brackets only for [_Tokens].
```
