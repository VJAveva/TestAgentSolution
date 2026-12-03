import { useEffect, useMemo, useRef, useState } from 'react';
import { useRenderCount } from '../../hooks/useRenderCount';
import { useExecutionDashboard } from '../../hooks/useExecutionDashboard';
import { useConnectionStore } from '../../stores/connectionStore';
import { useAgentStore } from '../../stores/agentStore';
import { useRunTimelineStore } from '../../stores/runTimelineStore';
import { StatsBar } from './StatsBar';
import {
  geometry, headerTexts, hhmm, ms, overBadge, rowText, runningText, runWindow, scaleFor, ticks,
  tooltip, xOf, widthOf, zoomSeconds, duration, approx, stepZoom, type Zoom,
} from '../../lib/timelineLayout';
import type { RowState, TimelineBar, TimelineRow } from '../../types/timeline';

const ROW_HEIGHT = 34;
const AGENT_COL = 260;
/** Fallback when the controller's events are not relayed to this hub. */
const RUNNING_POLL_MS = 5000;

const MAIN_CLASS: Record<string, string> = {
  Done: 'bg-acc-green/20 border border-acc-green text-acc-green',
  Failed: 'bg-acc-red/20 border border-acc-red text-acc-red',
  Running: 'bg-acc-blue/25 border border-acc-blue text-acc-blue',
  Waiting: 'border border-dashed border-text-muted text-text-muted',
};
const DOT_CLASS: Record<RowState | 'NotInRun', string> = {
  Running: 'bg-acc-blue', Failed: 'bg-acc-red', Done: 'bg-acc-green', Waiting: 'bg-text-muted', Idle: 'bg-text-muted', NotInRun: 'bg-text-muted/40',
};
const ZOOMS: { id: Zoom; label: string }[] = [
  { id: 'fit', label: 'Fit run' }, { id: '15m', label: '15 min' }, { id: '1h', label: '1 h' }, { id: '4h', label: '4 h' },
];

function accessibleName(b: TimelineBar): string {
  const state = b.kind === 'Done' ? 'done' : b.kind === 'Failed' ? 'failed' : b.kind === 'Running' ? 'running' : 'waiting';
  return `${b.step} on ${b.agent}, ${state}`;
}

export default function TimelineView() {
  useRenderCount('TimelineView');
  const dashboard = useExecutionDashboard();
  const connection = useConnectionStore(s => s.connection);
  const registered = useAgentStore(s => s.agents);
  const {
    runs, selectedId, model, error, zoom, followNow, onlyAgentsInRun,
    loadRuns, loadModel, select, onRunChanged, setZoom, setFollowNow, setOnlyAgentsInRun,
  } = useRunTimelineStore();

  const [now, setNow] = useState(() => Date.now());
  const [viewport, setViewport] = useState(800);
  const scrollRef = useRef<HTMLDivElement>(null);

  useEffect(() => { void loadRuns(); }, [loadRuns]);

  // Moves the now line, running bars and header texts; the model itself only changes on reload.
  useEffect(() => {
    const id = setInterval(() => setNow(Date.now()), 1000);
    return () => clearInterval(id);
  }, []);

  const isRunning = model?.header.isRunning ?? false;
  useEffect(() => {
    if (!isRunning) return;
    const id = setInterval(() => { void loadModel(); }, RUNNING_POLL_MS);
    return () => clearInterval(id);
  }, [isRunning, loadModel]);

  useEffect(() => {
    if (!connection) return;
    const onList = (d: { sessionId?: string }) => onRunChanged(d?.sessionId, true);
    const onProgress = (d: { sessionId?: string }) => onRunChanged(d?.sessionId, false);
    connection.on('ExecutionStarted', onList);
    connection.on('ExecutionCompleted', onList);
    connection.on('ExecutionCancelled', onList);
    connection.on('ActionProgress', onProgress);
    return () => {
      connection.off('ExecutionStarted', onList);
      connection.off('ExecutionCompleted', onList);
      connection.off('ExecutionCancelled', onList);
      connection.off('ActionProgress', onProgress);
    };
  }, [connection, onRunChanged]);

  useEffect(() => {
    const el = scrollRef.current;
    if (!el) return;
    if (el.clientWidth > 0) setViewport(el.clientWidth);
    if (typeof ResizeObserver === 'undefined') return;
    const ro = new ResizeObserver(() => { if (el.clientWidth > 0) setViewport(el.clientWidth); });
    ro.observe(el);
    return () => ro.disconnect();
  }, [model !== null]); // eslint-disable-line react-hooks/exhaustive-deps

  // Native listener: React's wheel handler is passive, so it could not stop the browser's own Ctrl+wheel page zoom.
  useEffect(() => {
    const el = scrollRef.current;
    if (!el) return;
    const onWheel = (e: WheelEvent) => {
      if (!e.ctrlKey) return;
      e.preventDefault();
      const store = useRunTimelineStore.getState();
      store.setZoom(stepZoom(store.zoom, e.deltaY < 0 ? -1 : 1));
    };
    el.addEventListener('wheel', onWheel, { passive: false });
    return () => el.removeEventListener('wheel', onWheel);
  }, [model !== null]); // eslint-disable-line react-hooks/exhaustive-deps

  // Layout changes with the model, zoom and viewport; while running, now can push the window wider.
  const window_ = useMemo(() => (model ? runWindow(model, now) : null), [model, now]);
  const scale = useMemo(
    () => (window_ ? scaleFor(window_, zoomSeconds(zoom, window_), viewport) : null),
    [window_?.startMs, window_?.endMs, zoom, viewport], // eslint-disable-line react-hooks/exhaustive-deps
  );
  const axis = useMemo(() => (scale ? ticks(scale) : []), [scale]);

  const rows: TimelineRow[] = useMemo(() => {
    if (!model) return [];
    if (onlyAgentsInRun) return model.rows;
    const known = new Set(model.rows.map(r => r.agent.toLowerCase()));
    const extra = registered
      .map(a => a.name)
      .filter(n => n && !known.has(n.toLowerCase()))
      .sort((a, b) => a.localeCompare(b))
      .map<TimelineRow>(agent => ({ agent, isController: false, inRun: false, state: 'Idle', focusBarId: null }));
    return [...model.rows, ...extra];
  }, [model, onlyAgentsInRun, registered]);

  const nowX = scale ? xOf(scale, now) : 0;
  useEffect(() => {
    const el = scrollRef.current;
    if (!followNow || !isRunning || !el) return;
    const target = Math.max(0, nowX - el.clientWidth * 0.7);
    if (Math.abs(el.scrollLeft - target) > 1) el.scrollLeft = target;
  }, [followNow, isRunning, nowX]);

  const showLog = (bar: TimelineBar) => {
    if (!model) return;
    dashboard?.selectSession(model.header.sessionId);
    dashboard?.selectAgent(bar.agent);
    window.location.hash = '#/monitor/log';
  };

  const texts = model ? headerTexts(model, now) : null;
  const barsById = useMemo(() => new Map((model?.bars ?? []).map(b => [b.id, b])), [model]);
  const running = useMemo(() => (model?.bars ?? []).filter(b => b.kind === 'Running'), [model]);
  const h = model?.header;

  return (
    <div className="flex flex-col h-full overflow-hidden">
      <StatsBar />

      {/* Header */}
      {h && texts && (
        <div className="px-4 pt-3 pb-2 space-y-2">
          <div className="flex flex-wrap items-center gap-2">
            <span className="text-sm font-semibold text-text-primary">{h.pipeline}</span>
            <span className={`text-[10px] px-1.5 py-0.5 rounded ${h.isRunning ? 'bg-acc-blue/20 text-acc-blue' : 'bg-white/10 text-text-secondary'}`}>{h.status}</span>
            <span className="text-[11px] text-text-muted">
              {[h.build, `started ${hhmm(ms(h.startedUtc))}`, `session ${h.sessionId}`].filter(Boolean).join(' · ')}
            </span>
          </div>
          <div className="flex flex-wrap gap-2">
            {[
              { label: 'Elapsed', value: texts.elapsed, mono: true },
              { label: 'Remaining', value: texts.remaining },
              { label: texts.finishNote, value: texts.finish },
              { label: 'Steps done', value: texts.steps },
              { label: 'Failed', value: texts.failed, bad: h.failed > 0 },
            ].map(k => (
              <div key={k.label} className="rounded border border-bdr bg-bg-card px-3 py-1 min-w-[84px]">
                <div className={`text-lg font-semibold ${k.bad ? 'text-acc-red' : 'text-text-primary'} ${k.mono ? 'font-mono' : ''}`}>{k.value}</div>
                <div className="text-[10px] text-text-muted">{k.label}</div>
              </div>
            ))}
          </div>
          <div className="flex items-center gap-2">
            <div className="flex-1 flex h-2 rounded overflow-hidden bg-white/10" role="img"
                 aria-label={`Progress ${Math.round(h.progressPercent)}%: done ${h.split.done}%, failed ${h.split.failed}%, running ${h.split.running}%, waiting ${h.split.waiting}%`}>
              <div className="bg-acc-green" style={{ width: `${h.split.done}%` }} />
              <div className="bg-acc-red" style={{ width: `${h.split.failed}%` }} />
              <div className="bg-acc-blue" style={{ width: `${h.split.running}%` }} />
            </div>
            <span className="text-[11px] text-text-muted">{Math.round(h.progressPercent)}%</span>
          </div>
        </div>
      )}

      {/* Toolbar */}
      <div className="flex flex-wrap items-center gap-3 px-4 py-1.5 border-y border-bdr text-xs">
        <label className="flex items-center gap-1.5 text-text-muted">
          Run
          <select
            aria-label="Run"
            className="bg-bg-surface border border-bdr rounded px-1.5 py-0.5 text-text-primary min-w-[300px]"
            value={selectedId ?? ''}
            onChange={e => { void select(e.target.value); }}
          >
            {runs.map(r => (
              <option key={r.sessionId} value={r.sessionId}>
                {`${r.isRunning ? '● ' : ''}${r.pipeline} · ${hhmm(ms(r.startedUtc))} · ${r.status}`}
              </option>
            ))}
          </select>
        </label>
        <div className="flex items-center gap-1" role="group" aria-label="Zoom">
          {ZOOMS.map(z => (
            <button key={z.id} type="button" aria-pressed={zoom === z.id} onClick={() => setZoom(z.id)}
              className={`px-2 py-0.5 rounded ${zoom === z.id ? 'bg-white/10 text-accent font-medium' : 'text-text-secondary hover:bg-white/5'}`}>
              {z.label}
            </button>
          ))}
        </div>
        <label className="flex items-center gap-1 text-text-secondary">
          <input type="checkbox" checked={followNow} onChange={e => setFollowNow(e.target.checked)} /> Follow now
        </label>
        <label className="flex items-center gap-1 text-text-secondary">
          <input type="checkbox" checked={onlyAgentsInRun} onChange={e => setOnlyAgentsInRun(e.target.checked)} /> Only agents in this run
        </label>
        <button type="button" onClick={() => { void loadRuns(); }} className="px-2 py-0.5 rounded border border-bdr text-text-secondary hover:bg-white/5">
          Refresh
        </button>
        <span className="flex flex-wrap items-center gap-2 text-[10px] text-text-muted" aria-hidden="true">
          <Legend cls={MAIN_CLASS.Done} label="Done" />
          <Legend cls={MAIN_CLASS.Failed} label="Failed" />
          <Legend cls={MAIN_CLASS.Running} label="Running" />
          <Legend cls="bg-acc-blue/10 border border-dashed border-acc-blue" label="Expected remaining" />
          <Legend cls="bg-acc-amber/30 border border-acc-amber" label="Over expected" />
          <Legend cls="bg-acc-teal/30 border border-dashed border-acc-teal" label="Reboot" />
          <Legend cls={MAIN_CLASS.Waiting} label="Waiting (forecast)" />
        </span>
      </div>

      {error && <div role="alert" className="px-4 py-1 text-xs text-acc-red">{error}</div>}

      {!model ? (
        <div className="text-center py-12 text-text-muted text-sm">
          {runs.length === 0 ? 'No runs yet. Start a pipeline to see its timeline.' : 'Loading the timeline…'}
        </div>
      ) : (
        <div className="flex-1 overflow-y-auto overflow-x-hidden">
          <div className="flex">
            {/* Agent column */}
            <div className="shrink-0 bg-bg-surface border-r border-bdr" style={{ width: AGENT_COL }}>
              <div className="h-6 px-2 flex items-center text-[10px] text-text-muted border-b border-bdr">Agent</div>
              {rows.map(r => {
                const focus = r.focusBarId ? barsById.get(r.focusBarId) : undefined;
                const status = rowText(r, focus, now, model.estimatesAvailable);
                return (
                  <div key={r.agent} className="flex items-center gap-2 px-2 border-b border-bdr" style={{ height: ROW_HEIGHT }} title={status}>
                    <span className={`w-2 h-2 rounded-full shrink-0 ${DOT_CLASS[r.inRun ? r.state : 'NotInRun']}`} />
                    <div className="min-w-0">
                      <div className="font-mono text-xs font-medium text-text-primary truncate">{r.agent}</div>
                      <div className="text-[10px] text-text-muted truncate" data-testid={`row-status-${r.agent}`}>{status}</div>
                    </div>
                  </div>
                );
              })}
            </div>

            {/* Time area */}
            <div ref={scrollRef} className="flex-1 overflow-x-auto" data-testid="timeline-scroll">
              {scale && (
                <div className="relative" style={{ width: widthOf(scale) }}>
                  <div className="relative h-6 border-b border-bdr">
                    {axis.map(t => (
                      <span key={t.x} className="absolute top-1 pl-1 text-[10px] font-mono text-text-muted" style={{ left: t.x }}>{t.label}</span>
                    ))}
                    {isRunning && (
                      <span className="absolute top-1 pl-1 text-[10px] font-semibold text-acc-red" style={{ left: nowX }}>now {hhmm(now)}</span>
                    )}
                  </div>
                  {axis.map(t => (
                    <div key={`g${t.x}`} className="absolute top-0 bottom-0 w-px bg-white/5 pointer-events-none" style={{ left: t.x }} />
                  ))}
                  {rows.map(r => (
                    <div key={r.agent} className="relative border-b border-bdr" style={{ height: ROW_HEIGHT }}>
                      {model.bars.filter(b => b.agent.toLowerCase() === r.agent.toLowerCase()).map(b => {
                        const g = geometry(b, scale, now);
                        if (g.width === 0) return null;
                        const badge = overBadge(b);
                        return (
                          <div key={b.id} className="absolute top-[7px] flex items-center" style={{ left: g.x }}>
                            <button
                              type="button"
                              className="relative h-5 rounded-[3px] focus:outline-none focus-visible:ring-2 focus-visible:ring-accent"
                              style={{ width: g.width }}
                              title={tooltip(b, now, model.estimatesAvailable)}
                              aria-label={accessibleName(b)}
                              onClick={() => showLog(b)}
                            >
                              <span className={`absolute left-0 top-0 h-5 rounded-[3px] text-[10px] pl-1 leading-5 overflow-hidden whitespace-nowrap text-left ${MAIN_CLASS[b.kind] ?? ''}`}
                                    style={{ width: g.mainWidth }}>
                                {g.width >= 70 ? b.step : ''}
                              </span>
                              {g.remainWidth > 0 && (
                                <span className="absolute top-0 h-5 rounded-[3px] bg-acc-blue/10 border border-dashed border-acc-blue" style={{ left: g.remainX, width: g.remainWidth }} />
                              )}
                              {g.overWidth > 0 && (
                                <span className="absolute top-0 h-5 rounded-[3px] bg-acc-amber/30 border border-acc-amber" style={{ left: g.overX, width: g.overWidth }} />
                              )}
                              {g.rebootWidth > 0 && (
                                <span className="absolute top-[14px] h-1.5 rounded-sm bg-acc-teal/30 border border-dashed border-acc-teal" style={{ left: g.rebootX, width: g.rebootWidth }} />
                              )}
                            </button>
                            {badge && <span className="ml-1 text-[10px] font-semibold text-acc-amber">{badge}</span>}
                          </div>
                        );
                      })}
                    </div>
                  ))}
                  {isRunning && (
                    <div className="absolute top-0 bottom-0 w-0.5 bg-acc-red pointer-events-none" style={{ left: nowX }} data-testid="now-line" />
                  )}
                </div>
              )}
            </div>
          </div>

          {/* Running now */}
          {running.length > 0 && (
            <div className="px-4 py-2 border-t border-bdr">
              <div className="text-xs font-semibold text-text-primary mb-1">Running now</div>
              <table className="w-full text-[11px]">
                <thead className="text-text-muted text-left">
                  <tr>
                    {['Agent', 'Step', 'Started', 'Elapsed', 'Expected', 'Remaining', 'Finish', 'Progress'].map(c => <th key={c} className="font-normal pr-3">{c}</th>)}
                  </tr>
                </thead>
                <tbody className="text-text-primary">
                  {running.map(b => <RunningRow key={b.id} bar={b} now={now} available={model.estimatesAvailable} />)}
                </tbody>
              </table>
            </div>
          )}
        </div>
      )}
    </div>
  );
}

function Legend({ cls, label }: { cls: string; label: string }) {
  return <span className="flex items-center gap-1"><span className={`inline-block w-3.5 h-2 rounded-sm ${cls}`} />{label}</span>;
}

function RunningRow({ bar, now, available }: { bar: TimelineBar; now: number; available: boolean }) {
  const start = ms(bar.startUtc) ?? now;
  const elapsed = (now - start) / 1000;
  const exp = available ? bar.expectedSeconds : null;
  const left = exp === null ? null : exp - elapsed;
  const percent = exp === null ? 0 : Math.min(100, Math.max(0, (100 * elapsed) / Math.max(1, exp)));
  return (
    <tr title={runningText(bar, now, available)}>
      <td className="pr-3 font-mono truncate">{bar.agent}</td>
      <td className="pr-3 truncate">{bar.step}</td>
      <td className="pr-3">{hhmm(start)}</td>
      <td className="pr-3">{duration(elapsed)}</td>
      <td className="pr-3">{exp === null ? (available ? 'no estimate' : 'unavailable') : `${approx(exp)} (${bar.sampleCount} run${bar.sampleCount === 1 ? '' : 's'})`}</td>
      <td className="pr-3">{left === null ? '—' : left >= 0 ? approx(left) : `${duration(-left)} over`}</td>
      <td className="pr-3">{exp === null ? '—' : `~${hhmm(start + exp * 1000)}`}</td>
      <td>
        <div className="h-1.5 w-28 rounded bg-white/10 overflow-hidden" role="progressbar" aria-label={bar.step}
             aria-valuenow={Math.round(percent)} aria-valuemin={0} aria-valuemax={100}>
          <div className="h-full bg-acc-blue" style={{ width: `${percent}%` }} />
        </div>
      </td>
    </tr>
  );
}
