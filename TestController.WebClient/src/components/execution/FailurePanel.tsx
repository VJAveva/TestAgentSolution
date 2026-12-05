import { useState } from 'react';
import { useExecutionDashboard } from '../../hooks/useExecutionDashboard';
import { duration, approx, hhmm, ms } from '../../lib/timelineLayout';
import type { RootCause, RunFailureAnalysis } from '../../types/failureAnalysis';

function caused(r: RootCause): string {
  const f = r.failedCount, n = r.notRunCount;
  const s = (k: number) => (k === 1 ? '' : 's');
  if (f > 0 && n > 0) return `${f} more failure${s(f)} and ${n} step${s(n)} not run, caused by this`;
  if (f > 0) return `${f} more failure${s(f)} caused by this`;
  if (n > 0) return `${n} step${s(n)} did not run because of this`;
  return '';
}

function facts(r: RootCause): string {
  const s = r.step;
  const parts: string[] = [];
  if (s.startedUtc) parts.push(`started ${hhmm(ms(s.startedUtc))}`);
  if (s.durationSeconds !== null)
    parts.push(s.expectedSeconds !== null
      ? `took ${duration(s.durationSeconds)} (expected ${approx(s.expectedSeconds)})`
      : `took ${duration(s.durationSeconds)}`);
  if (s.exitCode !== null) parts.push(`exit ${s.exitCode}`);
  return parts.join(' · ');
}

function RootCauseItem({ sessionId, root }: { sessionId: string; root: RootCause }) {
  const [open, setOpen] = useState(false);
  const dashboard = useExecutionDashboard();
  const summary = caused(root);

  const openLog = () => {
    dashboard?.selectSession(sessionId);
    dashboard?.selectAgent(root.step.agent);
    window.location.hash = '#/monitor/log';
  };

  return (
    <li className="mt-1.5">
      <div className="flex flex-wrap items-center gap-2">
        <span className="text-[9px] font-bold px-1 rounded-sm bg-acc-red text-white">ROOT CAUSE</span>
        <span className="text-xs font-medium text-text-primary">{root.step.label}</span>
        <span className="text-[11px] text-text-secondary">{facts(root)}</span>
        <button type="button" onClick={openLog}
          className="text-[10px] px-1.5 py-0.5 rounded border border-bdr text-accent hover:bg-white/5"
          aria-label={`Open the log of ${root.step.label}`}>
          Open log
        </button>
      </div>
      {root.step.reason && <div className="ml-4 mt-0.5 text-xs text-text-primary">{root.step.reason}</div>}
      {root.step.nextAction && <div className="ml-4 text-[11px] text-text-secondary">Next: {root.step.nextAction}</div>}
      {root.step.summaryPath && (
        <div className="ml-4 text-[11px] font-mono text-text-secondary break-all" title="Install summary">{root.step.summaryPath}</div>
      )}
      {root.step.errorLines.length > 0 && (
        <pre className="ml-4 mt-0.5 text-[11px] font-mono text-acc-red whitespace-pre-wrap">{root.step.errorLines.join('\n')}</pre>
      )}
      {summary && (
        <div className="ml-4 mt-0.5">
          <button type="button" aria-expanded={open} onClick={() => setOpen(!open)}
            className="text-[11px] text-text-secondary hover:text-text-primary">
            {open ? '▾' : '▸'} {summary}
          </button>
          {open && (
            <ul className="ml-4 text-[11px] text-text-muted">
              {root.consequences.map(c => (
                <li key={c.id}>{`${c.step} on ${c.agent} — ${c.kind === 'NotRun' ? 'did not run' : 'failed'}`}</li>
              ))}
            </ul>
          )}
        </div>
      )}
    </li>
  );
}

/** "Why did this run fail?" at the top of a failed run. */
export function FailurePanel({ analysis }: { analysis: RunFailureAnalysis }) {
  return (
    <section aria-label="Why did this run fail" className="mx-3 my-2 px-3 py-2 rounded border border-acc-red/50 border-l-4 border-l-acc-red bg-acc-red/10">
      <div className="text-xs font-semibold text-acc-red">Why did this run fail?</div>
      <div className="text-xs text-text-primary mt-0.5" data-testid="failure-verdict">{analysis.verdict}</div>
      <ul>
        {analysis.rootCauses.map(r => <RootCauseItem key={r.step.id} sessionId={analysis.sessionId} root={r} />)}
      </ul>
      {analysis.timeLostSeconds !== null && analysis.timeLostSeconds > 0 && (
        <div className="text-[11px] text-text-secondary mt-1.5">
          Time lost: the run went on for {duration(analysis.timeLostSeconds)} after the first root cause.
        </div>
      )}
    </section>
  );
}
