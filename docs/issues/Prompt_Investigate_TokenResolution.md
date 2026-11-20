# Prompt — Investigate token resolution bug (_Patch* tokens) and missing pre-flight checks

> Paste the code-audit ground rules first. **Part 1 is investigation only - no code changes.** Stop and report.

```
Investigate a token-resolution bug seen on controller JVGR22. Do not change code in Part 1.

EVIDENCE (pipeline 'SP2023R2SP2 - Sanity 5 Nodes Smoke E2E', Initialize ->
C:\TestControllerService\Parameters\SP2023R2SP2\SP2023R2SP2-pipeline-config.json, Profile 'Sanity')

1. Wrong value resolved.
   JSON Global section: "_PatchInstaller": "C:\\TestSetup\\SP2023R2SP2\\Patch\\Install_WSP_Patch.bat"
   Node Properties of action 'Install patch on jvkpri' (template InstallPatch), Command="[_PatchInstaller]":
   RESOLVED COMMAND shows  C:\TestSetup\SP2023R2SP2\Patch\Install-Build.bat   <- not in the JSON as that value.
   The tree also labels all patch steps "Install-Build.bat".
   Other keys in the same file: _Installer and _BaseInstaller = C:\TestSetup\SP2023R2SP2\Base\Install-Build.bat.

2. Backslashes doubled in a resolved UNC path.
   RESOLVED PARAMETERS for "[_PatchDropLocation] [_PatchSetup] 30" shows
   \\DevTFSBldoaksp\\REPL\\Ado\\SP-Patch\\OAK_SP2023R2SP2-P01_20261118.3\\Deliverables\\System Platform ... 30
   (the value in the file may itself be over-escaped - confirm which: file or resolver).

3. Value with spaces ("System Platform ...") is passed unquoted, so the batch file receives it split.

4. Pre-flight shows PASS "Every token used by this run resolves", but there are NO checks for
   [_PatchDropLocation], [_PatchInstaller], [_PatchSetup] (it checks _DropLocation, _BinariesFolder, _InstallFolder,
   _SetupFolder only). The patch steps are not validated at all.

INVESTIGATE AND REPORT (file:line for each):
A. Trace [_PatchInstaller] end to end: JSON load -> layer merge (Global / Profile / PipelinePin / GlobalVars /
   Trigger / RunOverride) -> token replace -> Node Properties "Resolved" view -> tree label -> what the engine
   actually sends to the agent. Where does "Patch\Install-Build.bat" come from? Check:
   - a cached / last-good copy of the parameter file, or a different file being read than the one shown
   - GlobalVariables.json or another layer defining _PatchInstaller
   - token replacement order / partial matching (e.g. a shorter key like _Installer or _Patch being replaced
     inside a longer token, or a regex without word boundaries)
   - the Node Properties / tree using a different resolver or a stale snapshot than the engine
   - a hard-coded default or a template-level value
   Write a failing unit test that reproduces the wrong value with a minimal JSON.
B. Backslashes: read the raw bytes of the _PatchDropLocation line in the file. Is the value over-escaped in the
   file, or does the resolver / display double them? Check JSON parsing, any Regex.Escape / string.Replace("\\")
   on values, and the display formatter. Reproduce with a test.
C. Quoting: how are resolved values with spaces passed to RunRemoteCommand (command line build, agent side)?
   Is there any quoting rule? What does the agent receive (log it)?
D. Pre-flight coverage: how does "Every token used by this run resolves" pick its token list (does it skip
   tokens inside Ref templates, or only check known names)? Why are the patch tokens not in the
   Controller files / Install sources checks? List every token used by this pipeline (including inside every Ref)
   and whether pre-flight checks it.
E. Is the Node Properties RESOLVED view, the pre-flight Parameters tab, and the engine using ONE resolver?
   If not, list each implementation and where they differ.
F. Any other tokens in the JVGR22 configs affected the same way (run the resolver over all pipelines and list
   tokens whose resolved value differs from the raw file value after JSON decoding).

For each finding: root cause, failing test name, proposed minimal fix, risk. Then STOP.
Do not print any password / secret values in the report or tests (mask them).
```

## Part 2 — Fix (only after I approve the report)

```
Fix per the approved report, one commit per root cause, each with the failing test from Part 1 now passing:
1. One resolver used by the engine, Node Properties, tree labels, pre-flight and web.
2. Exact, whole-token replacement only ([_Name] with the full name; longest-key-first is not enough).
3. Resolved values never altered (no extra escaping); display shows exactly what the agent receives.
4. Pre-flight checks EVERY token used by the run, including inside Ref templates; file/folder tokens
   (names ending Installer, Setup, Folder, Path, DropLocation, Response - confirm list in Part 1) get an
   existence check; a token whose value contains spaces in an unquoted parameter gets a WARN with the quick fix
   "wrap in quotes".
5. Pre-flight lists each patch token with PASS/FAIL like the product tokens.
Basic unit tests. Build/test -c Release. Do not push or deploy.
```
