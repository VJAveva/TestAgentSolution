// Layout and text rules for the run timeline. Mirrors TimelineLayout.cs so web and WPF read the same.
import type { RunTimeline, TimelineBar, TimelineRow } from '../types/timeline';

export type Zoom = 'fit' | '15m' | '1h' | '4h';

export const MIN_BAR_WIDTH = 6;
export const MIN_TICK_SPACING = 80;
const TICK_MINUTES = [1, 5, 15, 30, 60, 120, 240];

/** Server times are UTC; a value without a zone suffix is still UTC, not local. */
export function ms(iso: string | null | undefined): number | null {
  if (!iso) return null;
  return Date.parse(/(?:[zZ]|[+-]\d\d:\d\d)$/.test(iso) ? iso : `${iso}Z`);
}

/** Minutes east of UTC for the viewer, at that instant. Tests pass 0. */
export const localOffset = (atMs: number) => -new Date(atMs).getTimezoneOffset();

const pad = (n: number) => String(n).padStart(2, '0');

/** HH:mm in the viewer's time zone (or the given offset). */
export function hhmm(atMs: number | null, offsetMin?: number): string {
  if (atMs === null || Number.isNaN(atMs)) return '--:--';
  const d = new Date(atMs + (offsetMin ?? localOffset(atMs)) * 60_000);
  return `${pad(d.getUTCHours())}:${pad(d.getUTCMinutes())}`;
}

export interface Scale { startMs: number; endMs: number; pxPerSec: number }
export const xOf = (s: Scale, atMs: number) => ((atMs - s.startMs) / 1000) * s.pxPerSec;
export const widthOf = (s: Scale) => ((s.endMs - s.startMs) / 1000) * s.pxPerSec;

/** Run start to the later of expected finish, now (while running) and the last bar, padded 3% each side. */
export function runWindow(model: RunTimeline, nowMs: number): { startMs: number; endMs: number } {
  const start = ms(model.header.startedUtc)!;
  let end = ms(model.header.expectedFinishUtc) ?? start;
  if (model.header.isRunning && nowMs > end) end = nowMs;
  for (const b of model.bars) {
    const e = ms(b.endUtc);
    if (e !== null && e > end) end = e;
  }
  if (end <= start) end = start + 60_000;
  const padMs = Math.max(30_000, (end - start) * 0.03);
  return { startMs: start - padMs, endMs: end + padMs };
}

const ZOOM_ORDER: Zoom[] = ['15m', '1h', '4h', 'fit'];

/** Ctrl+wheel: negative zooms in (shorter span), positive zooms out; stops at the ends. */
export function stepZoom(zoom: Zoom, direction: number): Zoom {
  const i = ZOOM_ORDER.indexOf(zoom) + Math.sign(direction);
  return ZOOM_ORDER[Math.min(ZOOM_ORDER.length - 1, Math.max(0, i))];
}

export function zoomSeconds(zoom: Zoom, w: { startMs: number; endMs: number }): number {
  switch (zoom) {
    case '15m': return 15 * 60;
    case '1h': return 3600;
    case '4h': return 4 * 3600;
    default: return (w.endMs - w.startMs) / 1000;
  }
}

/** The viewport shows `visibleSeconds`; a longer window scrolls, a shorter one still fills the viewport. */
export function scaleFor(w: { startMs: number; endMs: number }, visibleSeconds: number, viewportPx: number): Scale {
  const pxPerSec = Math.max(1, viewportPx) / Math.max(1, visibleSeconds);
  const endMs = Math.max(w.endMs, w.startMs + visibleSeconds * 1000);
  return { startMs: w.startMs, endMs, pxPerSec };
}

export function tickStepMinutes(pxPerSec: number): number {
  return TICK_MINUTES.find(m => m * 60 * pxPerSec >= MIN_TICK_SPACING) ?? TICK_MINUTES[TICK_MINUTES.length - 1];
}

/** Ticks on whole steps of local time. */
export function ticks(s: Scale, offsetMin?: number): { x: number; label: string }[] {
  const stepMs = tickStepMinutes(s.pxPerSec) * 60_000;
  const off = (offsetMin ?? localOffset(s.startMs)) * 60_000;
  const firstLocal = Math.floor((s.startMs + off) / stepMs) * stepMs + stepMs;
  const out: { x: number; label: string }[] = [];
  for (let local = firstLocal; local - off <= s.endMs && out.length <= 500; local += stepMs) {
    out.push({ x: xOf(s, local - off), label: hhmm(local - off, offsetMin) });
  }
  return out;
}

export interface BarGeometry {
  x: number; width: number; mainWidth: number;
  remainX: number; remainWidth: number;
  overX: number; overWidth: number;
  rebootX: number; rebootWidth: number;
}
export const NO_BAR: BarGeometry = { x: 0, width: 0, mainWidth: 0, remainX: 0, remainWidth: 0, overX: 0, overWidth: 0, rebootX: 0, rebootWidth: 0 };

/** Done/failed/waiting: one part. Running: elapsed, then expected remainder or time over. Reboot adds its window. */
export function geometry(bar: TimelineBar, s: Scale, nowMs: number): BarGeometry {
  const start = ms(bar.startUtc);
  if (bar.kind === 'Skipped' || bar.kind === 'NotRun' || start === null) return NO_BAR;

  const x = xOf(s, start);
  const rel = (t: number) => Math.max(0, xOf(s, t) - x);
  let main = 0, remainX = 0, remain = 0, overX = 0, over = 0;

  if (bar.kind === 'Running') {
    const now = Math.max(nowMs, start);
    if (bar.expectedSeconds !== null) {
      const expectedEnd = start + bar.expectedSeconds * 1000;
      if (now <= expectedEnd) { main = rel(now); remainX = main; remain = rel(expectedEnd) - main; }
      else { main = rel(expectedEnd); overX = main; over = rel(now) - main; }
    } else main = rel(now);
  } else {
    const end = ms(bar.endUtc);
    main = end === null ? 0 : rel(end);
  }

  main = Math.max(MIN_BAR_WIDTH, main);
  if (remainX > 0 && remainX < main) remainX = main;
  if (overX > 0 && overX < main) overX = main;

  let rebootX = 0, reboot = 0;
  const sent = ms(bar.rebootSentUtc);
  if (bar.isReboot && sent !== null) {
    const back = ms(bar.backOnlineUtc) ?? (bar.kind === 'Running' ? nowMs : ms(bar.endUtc) ?? nowMs);
    rebootX = rel(sent);
    reboot = Math.max(0, rel(back) - rebootX);
  }

  const width = Math.max(main, remainX + remain, overX + over, rebootX + reboot);
  return { x, width, mainWidth: main, remainX, remainWidth: remain, overX, overWidth: over, rebootX, rebootWidth: reboot };
}

/** 45s, 8m, 1h 05m. */
export function duration(seconds: number): string {
  const t = Math.max(0, Math.round(seconds));
  if (t >= 3600) return `${Math.floor(t / 3600)}h ${pad(Math.floor((t % 3600) / 60))}m`;
  if (t >= 60) return `${Math.floor(t / 60)}m`;
  return `${t}s`;
}
export const approx = (seconds: number) => `~${duration(seconds)}`;

/** 1:12:05 or 08:14. */
export function clock(seconds: number): string {
  const t = Math.max(0, Math.floor(seconds));
  const h = Math.floor(t / 3600), m = Math.floor((t % 3600) / 60), s = t % 60;
  return h > 0 ? `${h}:${pad(m)}:${pad(s)}` : `${pad(m)}:${pad(s)}`;
}

export function runningText(bar: TimelineBar, nowMs: number, estimatesAvailable: boolean): string {
  const start = ms(bar.startUtc);
  const elapsed = start === null ? 0 : (nowMs - start) / 1000;
  if (!estimatesAvailable) return `${duration(elapsed)} · estimate unavailable`;
  if (bar.expectedSeconds === null) return `${duration(elapsed)} · no estimate yet`;
  const left = bar.expectedSeconds - elapsed;
  return left >= 0
    ? `${duration(elapsed)} of ${approx(bar.expectedSeconds)} · ${approx(left)} left`
    : `${duration(elapsed)} of ${approx(bar.expectedSeconds)} · ${duration(-left)} over`;
}

/** The status line under the agent name. */
export function rowText(row: TimelineRow, focus: TimelineBar | undefined, nowMs: number, estimatesAvailable: boolean, offsetMin?: number): string {
  if (!row.inRun) return 'Not in this run';
  if (!focus) return row.state === 'Idle' ? 'Idle' : row.state;
  switch (row.state) {
    case 'Running': return `${focus.step} · ${runningText(focus, nowMs, estimatesAvailable)}`;
    case 'Waiting': {
      const at = ms(focus.startUtc);
      return at === null ? `Idle · next: ${focus.step}`
        : `Idle · next: ${focus.step} ${focus.expectedSeconds === null ? '≥ ' : '~'}${hhmm(at, offsetMin)}`;
    }
    case 'Failed': return focus.exitCode !== null ? `${focus.step} failed (exit ${focus.exitCode})` : `${focus.step} failed`;
    case 'Done': return 'Done';
    default: return 'Idle';
  }
}

export interface HeaderTexts { elapsed: string; remaining: string; finish: string; finishNote: string; steps: string; failed: string }

/** A forecast with unestimated steps is a lower bound and says so; nothing is invented. */
export function headerTexts(model: RunTimeline, nowMs: number, offsetMin?: number): HeaderTexts {
  const h = model.header;
  const start = ms(h.startedUtc)!;
  const steps = `${h.stepsDone} / ${h.stepsTotal}`;
  const failed = String(h.failed);
  if (!h.isRunning) {
    const end = ms(h.finishedUtc) ?? ms(h.expectedFinishUtc)!;
    return { elapsed: clock((end - start) / 1000), remaining: '—', finish: hhmm(end, offsetMin), finishNote: 'finished', steps, failed };
  }
  const elapsed = clock((nowMs - start) / 1000);
  if (!model.estimatesAvailable) return { elapsed, remaining: '—', finish: '—', finishNote: 'estimate unavailable', steps, failed };

  const expected = ms(h.expectedFinishUtc)!;
  const left = (expected - nowMs) / 1000;
  const lb = h.finishIsLowerBound;
  return {
    elapsed,
    remaining: left <= 0 ? 'due now' : `${lb ? '≥ ' : ''}${approx(left)}`,
    finish: `${lb ? '≥ ' : '~'}${hhmm(expected, offsetMin)}`,
    finishNote: lb ? `${h.stepsWithoutEstimate} step${h.stepsWithoutEstimate === 1 ? '' : 's'} without estimate` : 'expected finish',
    steps,
    failed,
  };
}

/** "+8m" for a finished step that ran at least a minute over its estimate. */
export function overBadge(bar: TimelineBar): string {
  const s = ms(bar.startUtc), e = ms(bar.endUtc);
  if ((bar.kind !== 'Done' && bar.kind !== 'Failed') || bar.expectedSeconds === null || s === null || e === null) return '';
  const over = (e - s) / 1000 - bar.expectedSeconds;
  return over >= 60 ? `+${duration(over)}` : '';
}

const SOURCE_TEXT: Record<string, string> = {
  SameAgent: 'this agent', AnyAgent: 'any agent', RebootMedian: 'reboot median', Unavailable: 'unavailable',
};

/** Hover text for a bar. */
export function tooltip(bar: TimelineBar, nowMs: number, estimatesAvailable: boolean, offsetMin?: number): string {
  const t = (iso: string | null) => hhmm(ms(iso), offsetMin);
  const lines = [`${bar.step}  (${bar.agent})`, `Group: ${bar.groupPath || '(root)'}`];
  if (bar.kind === 'Running') {
    lines.push(`Running since ${t(bar.startUtc)}`, runningText(bar, nowMs, estimatesAvailable));
    const out = ms(bar.lastOutputUtc);
    if (out !== null) lines.push(`Last output ${duration((nowMs - out) / 1000)} ago`);
  } else if (bar.kind === 'Waiting') {
    lines.push(bar.expectedSeconds === null
      ? `Waiting · starts ≥ ${t(bar.startUtc)} · no estimate`
      : `Waiting · starts ~${t(bar.startUtc)} · takes ${approx(bar.expectedSeconds)}`);
  } else if (bar.kind === 'Done' || bar.kind === 'Failed') {
    const s = ms(bar.startUtc), e = ms(bar.endUtc);
    const took = s !== null && e !== null ? (e - s) / 1000 : 0;
    lines.push(`${bar.kind} ${t(bar.startUtc)}–${t(bar.endUtc)} · took ${duration(took)}`);
    if (bar.expectedSeconds !== null)
      lines.push(took > bar.expectedSeconds ? `Expected ${approx(bar.expectedSeconds)} · +${duration(took - bar.expectedSeconds)} over` : `Expected ${approx(bar.expectedSeconds)}`);
    if (bar.kind === 'Failed' && bar.exitCode !== null) lines.push(`Exit code ${bar.exitCode}`);
    if (bar.reason) lines.push(bar.reason);
  } else {
    lines.push(bar.kind === 'Skipped' ? 'Skipped' : 'Not run');
  }
  if ((bar.kind === 'Running' || bar.kind === 'Waiting') && estimatesAvailable && bar.expectedSeconds !== null)
    lines.push(`Estimate: ${SOURCE_TEXT[bar.estimateSource] ?? 'none'}, ${bar.sampleCount} run(s)`);
  if (bar.timeoutSeconds > 0) lines.push(`Timeout ${duration(bar.timeoutSeconds)}`);
  const sent = ms(bar.rebootSentUtc);
  if (bar.isReboot && sent !== null) {
    const back = ms(bar.backOnlineUtc);
    lines.push(back !== null ? `Reboot ${hhmm(sent, offsetMin)} · back online ${hhmm(back, offsetMin)}` : `Reboot sent ${hhmm(sent, offsetMin)} · waiting for the agent`);
  }
  lines.push("Click to see this agent's log");
  return lines.join('\n');
}
