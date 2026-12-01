import { Fragment, useState } from 'react';
import { ChevronDown, ChevronRight } from 'lucide-react';
import {
  useValidationStore,
  matchesFilter,
  revealInTree,
  type PipelineReadiness,
  type ValidationFilter,
  type ValidationProblemDto,
} from '../../stores/validationStore';

const STATUS_STYLE: Record<PipelineReadiness | ValidationProblemDto['severity'], string> = {
  Fail: 'border-acc-red/40 text-acc-red',
  Warn: 'border-acc-yellow/40 text-acc-yellow',
  Info: 'border-bdr text-text-muted',
  Pass: 'border-acc-green/40 text-acc-green',
  Ok: 'border-acc-green/40 text-acc-green',
};

const LABEL: Record<PipelineReadiness | ValidationProblemDto['severity'], string> = {
  Fail: 'FAIL', Warn: 'WARN', Info: 'INFO', Pass: 'OK', Ok: 'OK',
};

const SEVERITY_RANK: Record<ValidationProblemDto['severity'], number> = { Fail: 0, Warn: 1, Info: 2, Pass: 3 };

/** Validate All Pipelines: every pipeline's readiness in one table. Never runs anything. */
export default function ValidateAllModal() {
  const { open, result, loading, error, filter, fullMode, run, close, setFilter, setFullMode } = useValidationStore();
  const [expanded, setExpanded] = useState<string | null>(null);
  const [copied, setCopied] = useState(false);

  if (!open) return null;

  const rows = (result?.pipelines ?? []).filter(p => matchesFilter(p.status, filter));
  const chips: { key: ValidationFilter; label: string; count: number; tone: string }[] = [
    { key: 'All', label: 'All', count: result?.pipelines.length ?? 0, tone: 'text-text-s' },
    { key: 'Fail', label: 'Fail', count: result?.counts.fail ?? 0, tone: 'text-acc-red' },
    { key: 'Warn', label: 'Warn', count: result?.counts.warn ?? 0, tone: 'text-acc-yellow' },
    { key: 'OK', label: 'OK', count: result?.counts.ok ?? 0, tone: 'text-acc-green' },
  ];

  async function copy() {
    if (!result) return;
    try {
      await navigator.clipboard.writeText(result.text);
      setCopied(true);
      setTimeout(() => setCopied(false), 1500);
    } catch {
      setCopied(false);
    }
  }

  function save() {
    if (!result) return;
    const url = URL.createObjectURL(new Blob([result.markdown], { type: 'text/markdown' }));
    const a = document.createElement('a');
    a.href = url;
    a.download = `validate-all_${new Date().toISOString().slice(0, 19).replace(/[:T]/g, '')}.md`;
    a.click();
    URL.revokeObjectURL(url);
  }

  function navigate(tag: string, step?: string | null) {
    if (revealInTree(tag, step)) close();
  }

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-black/60 p-4" onClick={close}>
      <div
        role="dialog"
        aria-modal="true"
        aria-label="Validate All Pipelines"
        className="flex max-h-[85vh] w-full max-w-5xl flex-col rounded-lg border border-bdr bg-bg-card p-4"
        onClick={e => e.stopPropagation()}
        onKeyDown={e => { if (e.key === 'Escape') close(); }}
      >
        <div className="mb-2 flex items-start justify-between gap-4">
          <div>
            <h2 className="text-sm font-semibold text-text-p">Validate All Pipelines</h2>
            <p role="status" aria-live="polite" className={`text-xs ${
              !result ? 'text-text-muted' : result.exitCode === 2 ? 'text-acc-red' : result.exitCode === 1 ? 'text-acc-yellow' : 'text-acc-green'}`}>
              {loading ? 'Checking\u2026' : result
                ? `${result.summary} - ${result.elapsedSeconds.toFixed(1)}s - ${result.mode === 'Full' ? 'Full (live checks)' : 'Quick (no network)'}`
                : ''}
            </p>
            {result?.notes.map(n => <p key={n} className="text-[11px] text-acc-yellow">{n}</p>)}
            {error && <p className="text-xs text-acc-red">{error}</p>}
          </div>
          <button className="text-xs text-text-muted hover:text-text-p" onClick={close}>Close</button>
        </div>

        <div className="mb-2 flex flex-wrap items-center gap-2">
          {chips.map(c => (
            <button
              key={c.key}
              aria-pressed={filter === c.key}
              aria-label={`Show ${c.key === 'All' ? 'all' : c.label} pipelines`}
              className={`rounded-full border px-3 py-0.5 text-[11px] ${c.tone} ${
                filter === c.key ? 'border-accent bg-accent/15 font-semibold' : 'border-bdr hover:bg-white/5'}`}
              onClick={() => setFilter(c.key)}
            >
              {c.label} {c.count}
            </button>
          ))}
          <label className="ml-auto flex items-center gap-1 text-[11px] text-text-s"
                 title="Full also checks paths, shares, agents and disk. Needs trigger permission.">
            <input type="checkbox" checked={fullMode} onChange={e => setFullMode(e.target.checked)} />
            Full mode (live checks)
          </label>
        </div>

        <div className="min-h-0 flex-1 overflow-auto rounded border border-bdr">
          <table className="w-full text-left text-xs">
            <thead className="sticky top-0 bg-bg-surface text-[10px] uppercase tracking-wide text-text-muted">
              <tr>
                <th className="w-6 px-2 py-1" aria-label="Expand" />
                <th className="w-16 px-2 py-1">Status</th>
                <th className="px-2 py-1">Pipeline</th>
                <th className="px-2 py-1">Parameter file / profile</th>
                <th className="px-2 py-1">Problems</th>
              </tr>
            </thead>
            <tbody>
              {rows.map(p => {
                const isOpen = expanded === p.tag;
                return (
                  <Fragment key={p.tag}>
                    <tr
                      className="cursor-pointer border-t border-bdr hover:bg-white/5"
                      tabIndex={0}
                      aria-expanded={isOpen}
                      onClick={() => setExpanded(isOpen ? null : p.tag)}
                      onDoubleClick={() => navigate(p.tag)}
                      onKeyDown={e => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); setExpanded(isOpen ? null : p.tag); } }}
                    >
                      <td className="px-2 py-1 text-text-muted">{isOpen ? <ChevronDown size={12} /> : <ChevronRight size={12} />}</td>
                      <td className="px-2 py-1">
                        <span className={`rounded border px-1.5 text-[10px] font-bold ${STATUS_STYLE[p.status]}`}>{LABEL[p.status]}</span>
                      </td>
                      <td className="px-2 py-1 font-semibold text-text-p">{p.tag}</td>
                      <td className="px-2 py-1 text-text-s">{p.parameterSource}</td>
                      <td className="px-2 py-1 text-text-p">{p.problemSummary}</td>
                    </tr>
                    {isOpen && (
                      <tr className="bg-bg-surface/40">
                        <td />
                        <td colSpan={4} className="px-2 py-2">
                          {p.buildNote && <p className="mb-1 text-[11px] italic text-text-muted">{p.buildNote}</p>}
                          <ul className="mb-2 space-y-1">
                            {[...p.problems].sort((a, b) => SEVERITY_RANK[a.severity] - SEVERITY_RANK[b.severity]).map((x, i) => (
                              <li key={i}>
                                <button
                                  className={`w-full rounded border px-2 py-1 text-left ${STATUS_STYLE[x.severity]} hover:bg-white/5`}
                                  title="Double-click or press Enter to select this step in the tree"
                                  onDoubleClick={() => navigate(p.tag, x.steps[0])}
                                  onKeyDown={e => { if (e.key === 'Enter') navigate(p.tag, x.steps[0]); }}
                                >
                                  <span className="font-semibold">{LABEL[x.severity]}</span>
                                  <span className="text-text-p"> &mdash; {x.message}</span>
                                  {x.steps.length > 1 && <div className="text-[11px] text-text-muted">Steps: {x.steps.join(', ')}</div>}
                                  {x.fixHint && <div className="text-[11px] text-text-muted">Fix: {x.fixHint}</div>}
                                </button>
                              </li>
                            ))}
                          </ul>
                          {p.tokens.length > 0 && (
                            <table className="w-full text-[11px]" aria-label={`Tokens used by ${p.tag}`}>
                              <thead className="text-[10px] uppercase text-text-muted">
                                <tr>
                                  <th className="px-1 py-0.5">Token</th>
                                  <th className="px-1 py-0.5">Value</th>
                                  <th className="px-1 py-0.5">Source</th>
                                  <th className="px-1 py-0.5">Used by</th>
                                </tr>
                              </thead>
                              <tbody>
                                {p.tokens.map(t => (
                                  <tr key={t.token} className="border-t border-bdr/50">
                                    <td className="px-1 py-0.5 font-mono text-acc-blue">[{t.token}]</td>
                                    <td className="break-all px-1 py-0.5 font-mono text-text-p">{t.value}</td>
                                    <td className="px-1 py-0.5 text-text-s">{t.sourceLayer}</td>
                                    <td className="px-1 py-0.5 text-text-muted">{t.usedBy.join(', ')}</td>
                                  </tr>
                                ))}
                              </tbody>
                            </table>
                          )}
                        </td>
                      </tr>
                    )}
                  </Fragment>
                );
              })}
            </tbody>
          </table>
        </div>

        <div className="mt-3 flex gap-2">
          <button className="rounded border border-bdr px-3 py-1 text-xs text-text-s hover:bg-white/5 disabled:opacity-50"
                  disabled={loading} onClick={() => void run()}>
            Re-check
          </button>
          <button className="rounded border border-bdr px-3 py-1 text-xs text-text-s hover:bg-white/5 disabled:opacity-50"
                  disabled={!result} onClick={() => void copy()}>
            {copied ? 'Copied' : 'Copy'}
          </button>
          <button className="rounded border border-bdr px-3 py-1 text-xs text-text-s hover:bg-white/5 disabled:opacity-50"
                  disabled={!result} onClick={save}>
            Save report&hellip;
          </button>
        </div>
      </div>
    </div>
  );
}
