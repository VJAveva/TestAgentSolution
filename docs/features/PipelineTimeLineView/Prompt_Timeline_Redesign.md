# Prompt — Redesign the run Timeline tab (elapsed / remaining / expected finish)

> Mockup: `Timeline_Mockup.html` (put it in docs/features/Timeline/). Paste the code-audit ground rules first.
> One part at a time; stop after each. Basic unit tests per part. Build/test -c Release. Do not push or deploy.

## Problems today (screenshot of SP2026-WARM Setup run)
- No time axis labels, no "now" line - you cannot tell what time anything happened.
- The whole window is squashed: finished steps become 2-pixel dots; only the running step is readable.
- No durations, no elapsed / remaining / expected finish for the running step or the run.
- Rows for agents not used by this run (jvgr1..jvkpri in a WARM run), and an unlabelled first row.
- Reboots, failures and waiting steps look the same as success.

## Target (see mockup)
1. **Header**: pipeline, status pill, run id, build, start time; KPIs Elapsed | Remaining | Expected finish |
   Steps done (x / y) | Failed; one progress bar weighted by expected time (done / failed / running / waiting).
2. **Toolbar**: Zoom Fit run / 15 min / 1 h / 4 h (plus Ctrl+wheel), **Follow now** (keeps "now" in view),
   **Only agents in this run** (default on), legend.
3. **Time axis** with readable ticks (auto step 5/15/30/60 min by zoom) and a red **now** line + label.
4. **One row per agent** (+ Controller). Left column: agent name, status dot, current step,
   "8m of ~24m · ~16m left", or "Idle · next: <step> ~<time>", or "Failed (exit N)".
5. **Bars per action**:
   - Done = green, Failed = red, label "<step> · <duration>" (truncated, full text in tooltip).
   - Running = solid blue for elapsed + **striped "expected remaining"** part up to the expected end.
   - Over expected = amber extension past the expected end ("+8m").
   - Reboot / agent offline = grey hatched segment between "reboot sent" and "agent back online".
   - Waiting (not started) = dashed outline at its **forecast** start and length.
   - Minimum bar width so short steps stay visible and clickable.
6. **Tooltip / click** on a bar: step name, agent, started, ended or elapsed, expected (and from how many runs),
   remaining, finish time, timeout, exit code, last output time; click opens the step in Pipeline tab / log filtered.
7. **"Running now" table** under the timeline: Agent | Step | Started | Elapsed | Expected | Remaining | Finish ~ | Progress.
8. Live update every second for elapsed (no full redraw); structure updates on events.
9. Theme brushes (light/dark), keyboard access, AutomationProperties.Name. Same design in WPF and web.

## Expected duration (the key logic)
- Expected = **median of the last 5 successful runs of the same step** (same step path / Tag + agent + pipeline).
  Fallback: same step on any agent; else "no estimate" (show elapsed only, no fake ETA; timeout shown as limit).
- Remaining = max(expected - elapsed, 0); when elapsed > expected show "over by Xm" (amber), not a negative number.
- Run expected finish = forecast of the remaining plan respecting Sequential / Parallel groups
  (parallel group ends at its longest branch; sequential sums), skipped steps = 0, reboot wait = median reboot time.
- Recompute on every step start / end. Progress % = completed expected time / total expected time.

---

## Part 0 - Investigate (no changes)
```
Investigate the current Timeline tab (WPF and web). Report with file:line:
1. Control used, how bars are positioned/scaled, why finished steps collapse to dots, why non-participating
   agents and an unlabelled row appear.
2. What timing data exists per action: start, end, status, exit code, reboot sent / agent back online,
   last output time. Is it persisted per run (history DB) so medians can be computed?
3. How the pipeline structure (Sequential / Parallel / Ref / Skip / RunWhen) can be walked to forecast.
4. Live update mechanism (events / SignalR) available to the Timeline in WPF and web.
Propose the data model (TimelineModel), the ETA service, and the order. Stop.
```

## Part 1 - Duration history + ETA service (Core, no UI)
```
1. Persist per action per run: step key (pipeline + step path), agent, start, end, status, exit code,
   reboot sent / back online. (Reuse existing history store; migration if needed.)
2. IDurationEstimator: median of last 5 successful runs (fallbacks as above), with sample count.
3. IRunForecaster: walks the plan (Sequential / Parallel / Ref / Skip / RunWhen) from the current state and returns
   per-action forecast start/end, run expected finish, progress %.
4. Basic tests: median + fallback + "no estimate"; parallel = longest branch; over-expected; skipped = 0.
```

## Part 2 - TimelineModel + WPF view
```
Build the WPF Timeline per the mockup: header KPIs + progress, toolbar (zoom, follow now, only agents in run),
axis + now line, agent rows with left status column, bar types (done, failed, running + expected remaining,
over expected, reboot, waiting forecast), min bar width, tooltip, click -> step / filtered log, Running-now table.
Elapsed ticks every second without full redraw. Basic tests on TimelineModel (bar positions, row list,
labels); one smoke test that the tab opens.
```

## Part 3 - Web client
```
Same TimelineModel from the API (GET /api/runs/{id}/timeline + live events). React view matching the mockup.
Basic component tests.
```

## Acceptance
1. A finished 4-minute step in a 2-hour run is readable (label or min width + tooltip).
2. Axis shows times; now line moves; Follow now keeps it in view.
3. Running step shows elapsed, expected, remaining, finish time; over-expected turns amber with "+Xm".
4. Run header shows elapsed, remaining, expected finish; they update when steps start/finish.
5. Only agents used by the run are listed (toggle shows all).
6. Reboot gaps, failures and waiting steps are visually distinct.
7. No history -> "no estimate", never a made-up ETA.
8. WPF and web show the same values for the same run.
