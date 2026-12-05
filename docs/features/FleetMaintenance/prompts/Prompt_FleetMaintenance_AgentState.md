# Prompt — Fleet maintenance: precise agent state, pending updates, reboot reasons

> Paste the code-audit ground rules first. **Part 0 is investigation only.** One part at a time; stop after each.
> Basic unit tests per part. Build/test -c Release. Do not push or deploy.
> **Rule kept from earlier:** this tool only *detects and reports* Windows updates. It never installs them.

## What is wrong today (JVGR22 screenshot, Fleet > Windows updates)
- 13 agents, **0 reporting**, **13 "scan not proven"**, Last report = **never** for every agent - no data reaches the panel.
- Update state column says "not reported" with no reason (agent offline? old agent? scan error? permission?).
- "Check for updates" spins ("Checking...") with no result or error.
- History: most Reboot / Revert rows are **Failed** with 0:05-0:08 durations and **no reason** shown.
- "Reboot required" never explains *why* a reboot is needed.

---

## Part 0 - Investigate (no changes)
```
Investigate the Fleet maintenance "Windows updates" panel end to end. Do not change code. Report with file:line:
1. Data path: which agent code collects update/reboot state, when it runs (on demand / timer), how it is sent
   to the controller, where the controller stores it, how the panel reads it. Why does every agent show
   Last report = never and "scan not proven"? Reproduce with one agent (WARMGR) and show the agent-side log.
2. "Check for updates": what it calls on the agent, timeouts, and why it stays "Checking..." with no result.
3. Pending-updates logic: API used (Windows Update Agent COM? Get-HotFix? registry?), search criteria,
   how errors (HRESULT) are handled, behaviour with WSUS / no internet / proxy.
4. Reboot-required logic: which signals are checked today.
5. History "Failed" rows: what marks a Reboot / Revert as failed (timeout, agent not back, exit code),
   and why the reason is not shown. List the last 10 failures with their real cause from the logs.
6. Does any code path INSTALL updates? (Must stay disabled / refused by the server.)
Then stop: root causes, proposed fixes, order.
```

## Part 1 - Agent: one precise state probe (read-only)
```
Add AgentStateProbe on the agent (runs on demand + every 6 h + after each reboot). Read-only; no installs.
Returns one JSON record, each item with value, checkedAt, source, and error (code + plain meaning) if it failed:

A. Machine: OS caption + build, last boot time (uptime), free disk C:, logged-on user / session id,
   agent version, TestAgentGrpc running in session 0 or interactive.
B. Reboot required - check ALL of these and list every one that is true, as the "reasons":
   - CBS: HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending
   - Windows Update: HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired
   - Pending file renames: HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\PendingFileRenameOperations
     (report the first few file names)
   - Computer rename pending: ActiveComputerName != ComputerName
   - Pending domain join: HKLM\SYSTEM\CurrentControlSet\Services\Netlogon (JoinDomain / AvoidSpnSet)
   - HKLM\SOFTWARE\Microsoft\Updates\UpdateExeVolatile (non-zero)
   - ConfigMgr client (only if installed): CCM_ClientUtilities.DetermineIfRebootPending
   Each reason has a plain label, e.g. "Windows Update finished installing and needs a restart".
C. Pending updates (search only): Windows Update Agent COM, Microsoft.Update.Session ->
   CreateUpdateSearcher().Search("IsInstalled=0 and IsHidden=0"), timeout 5 min.
   Per update: KB, title, classification (Security / Critical / Other), size, reboot behaviour.
   Also: update source (WSUS server from policy, or Microsoft Update), last successful search time,
   last install (QueryHistory latest success: date + KB).
   On error: HRESULT + plain meaning (e.g. 0x8024402C "cannot reach update server - proxy/DNS",
   0x80244022 "update server busy", 0x8024401C "timeout"), never a silent "not reported".
D. Overall state, derived in Core (one function, unit tested):
   Offline | Not reported (reason) | Scan failed (error) | Reboot required (reasons) |
   Updates pending (n, security n) | Up to date.
Basic tests: each reboot signal -> reason; HRESULT -> meaning; derived state table.
```

## Part 2 - Controller: store, freshness, failure reasons
```
1. Store the latest probe per agent + history; "Last report" = probe time; stale > 24 h = amber.
2. "Check now": sends a probe request, shows progress, times out after 6 min with the reason
   ("agent did not answer", "scan error 0x...") - never stays "Checking...".
3. History: every Reboot / Revert row stores and shows its failure reason
   (agent not back within N min / revert API error text / exit code / cancelled) and the duration.
   Reboot success = agent back online AND a new boot time reported.
4. Server refuses any update INSTALL request ("disabled by policy"); test it.
```

## Part 3 - UI redesign of the panel (WPF + web)
```
1. Summary tiles that add up to the agent count: Up to date | Updates pending | Reboot required |
   Scan failed | Not reported | Offline. Click a tile = filter.
2. Table per agent: Agent | State (coloured pill) | Reason (one plain line, e.g.
   "Restart needed: Windows Update installed KB5048667" or "Scan failed: cannot reach WSUS (0x8024402C)") |
   Pending (n, security n) | Last boot | Last report (age, amber if stale) | In pipeline? | Actions.
3. Expand a row: all reboot reasons, pending update list (KB, title, class), last install, update source,
   raw probe time per item, agent version, session info.
4. Actions only when they make sense: "Check now" always; "Reboot" only when reboot required AND the agent
   is idle and not locked by a pipeline (otherwise disabled with the reason); "Snooze 4h" only on reboot required.
   "Reboot all ready" = only agents that are reboot-required + idle, with a confirm listing them.
5. History table: Result + Reason column; failures first filter.
Theme brushes, keyboard access, AutomationProperties.Name.
```

## Acceptance
1. After Part 1 + 2, every agent shows a real state; none stays "not reported" without a reason.
2. An agent with a pending CBS reboot shows "Reboot required" with that reason in plain words.
3. A WSUS/network error shows the HRESULT and its meaning.
4. "Check now" finishes with a result or a reason within 6 minutes.
5. Every failed Reboot / Revert in history shows why it failed.
6. Reboot is never offered for an agent running a pipeline.
7. No code path installs Windows updates; the server refuses it.
