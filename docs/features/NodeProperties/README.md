---
feature: NodeProperties
status: Implemented
owner: Vinodkumar Javvadi
code: [TestControllerGrpc/Controls/TokenField.xaml, TestControllerGrpc/ViewModels/TokenFieldVM.cs, TestControllerGrpc/Views/Behaviors/TokenSegments.cs, TestControllerGrpc/ViewModels/TreeNodeViewModel.cs, TestControllerGrpc.Core/Services/MailLists.cs, TestControllerGrpc.Core/Services/TokenDisplay.cs, TestControllerGrpc.Core/Preflight/PreflightRunner.Mail.cs]
tests: [TestControllerGrpc.Tests/ViewModels/TokenFieldTests.cs, TestControllerGrpc.Tests/Ui/TokenFieldRenderTests.cs, TestControllerGrpc.Tests/Services/MailListsTests.cs, TestControllerGrpc.Tests/Services/TokenDisplaySegmentTests.cs, TestControllerGrpc.Tests/Preflight/PreflightMailTests.cs]
last-verified: 2026-12-03
---

# Node Properties: resolved values

## What it does
- Every token field of an action shows, under the box, what the run will use (grey, monospace) with a status icon
  (✓ / ⚠ / ✗) at the right: RunCommand / RunRemoteCommand Command, Parameters, Completion check, Agent name,
  UserName, Password (resolved line always fully masked), and SendMail From, To, Cc, Title, Body, Attachment, Embed,
  Large files share. One shared control (`TokenField`).
- Hovering the resolved line says which values it used: "Resolved for <pipeline>'s Initialize values" or
  "Values used in run <id>" when viewing a run. Hover a token for its value and layer (Global, Profile, Pipeline,
  GlobalVars, Trigger, this run). Secrets show as `••••••`. A token with no
  value shows in red as `[_Name] not set`. A Library node with no pipeline context shows "Choose…".
- **SendMail To / Cc**: entries separated by `,` or `;` (also inside a token value). Each address is a chip; an
  invalid one is a red chip with ⚠; a count line reads "To: 3 recipients". The sender uses the same parser and
  sends nothing if any entry is invalid or unresolved (the step fails with the reason). Cc is new.
- **SendMail Attachment / Embed**: several paths separated by `,` or `;`. Each path gets a line: found (size),
  not found, could not be checked, not set, or "will be created by an earlier step in this run". Total size is
  shown, with a warning over 10 MB.
- **Pre-flight** (Settings / Controller files): an invalid or missing recipient FAILs; an unresolved token in any
  mail field FAILs (Token resolution); a missing attachment WARNs, or is INFO when an earlier step names its folder.

## How to use
- WPF: select an action in the tree; Node Properties shows the fields.

## Config / files
- `Cc` attribute on `<Action Type="SendMail">` in WatchList.xml.
- File states are probed from the controller and cached for 30 s; pre-flight probes them again (not in Validate All).

## How to test
```powershell
dotnet test TestControllerGrpc.Tests -c Release --filter "FullyQualifiedName~TokenField|FullyQualifiedName~MailListsTests|FullyQualifiedName~TokenDisplaySegmentTests|FullyQualifiedName~PreflightMailTests"
```
- `TokenFieldRenderTests` draws the real control with the app theme; set `TOKENFIELD_PNG` to a folder to save pictures.

## Known gaps
- "Will be created" is a heuristic: a path counts as produced when it is under a folder named in an earlier
  step's resolved Command or Parameters.
- The web client and the standalone WebApi do not show these fields; SendMail runs only in the WPF controller.
