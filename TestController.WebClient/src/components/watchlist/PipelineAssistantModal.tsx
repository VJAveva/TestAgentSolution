import { useState } from 'react';
import { ChevronDown, ChevronRight } from 'lucide-react';
import { usePipelineAssistantStore } from '../../stores/pipelineAssistantStore';

/**
 * "Describe the pipeline": one sentence, chips for the questions, a proposal card per pipeline, problems in red
 * with the fix, the WatchItem XML collapsed. Accept adds the pipelines as one change set; Undo takes them out.
 */
export default function PipelineAssistantModal({ canAuthor, onChanged }: {
  canAuthor: boolean;
  /** Called after Accept or Undo changed the WatchList: reload the tree, then run Validate All. */
  onChanged: () => void | Promise<void>;
}) {
  const { open, request, proposal, busy, message, error, canUndo, close, setRequest, propose, answer, edit, accept, undo } =
    usePipelineAssistantStore();
  const [shownXml, setShownXml] = useState<string | null>(null);

  if (!open) return null;

  const fails = proposal?.problems.filter(p => p.level === 'FAIL').length ?? 0;
  const canAccept = canAuthor && !busy && !!proposal?.proposalId && fails === 0;
  const authorHint = canAuthor ? undefined : 'Adding pipelines needs an Administrator in Secured mode.';

  async function onAccept() {
    if (await accept()) {
      close();
      await onChanged();
    }
  }

  async function onUndo() {
    if (await undo()) await onChanged();
  }

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-black/60 p-4" onClick={close}>
      <div
        role="dialog"
        aria-modal="true"
        aria-label="Describe a pipeline"
        className="flex max-h-[85vh] w-full max-w-3xl flex-col rounded-lg border border-bdr bg-bg-card p-4"
        onClick={e => e.stopPropagation()}
        onKeyDown={e => { if (e.key === 'Escape') close(); }}
      >
        <h2 className="text-sm font-semibold text-text-p">Describe the pipeline</h2>
        <p className="mb-2 text-xs text-text-s">
          For example: SP2026 five nodes with patch. The assistant uses the Library templates and the release parameter file.
        </p>

        <form className="mb-3 flex gap-2" onSubmit={e => { e.preventDefault(); void propose(); }}>
          <input
            aria-label="Describe the pipeline"
            className="flex-1 rounded border border-bdr bg-white/5 px-2 py-1 text-sm text-text-p"
            maxLength={500}
            value={request}
            onChange={e => setRequest(e.target.value)}
            autoFocus
          />
          <button type="submit" disabled={busy || !request.trim()}
                  className="rounded bg-accent/15 px-3 py-1 text-xs font-medium text-accent hover:bg-accent/25 disabled:opacity-40">
            Propose
          </button>
        </form>

        <div className="min-h-0 flex-1 overflow-y-auto">
          {proposal?.questions.map(q => (
            <div key={q.id} className="mb-3">
              <div className="mb-1 text-xs font-semibold text-text-p">{q.text}</div>
              <div className="flex flex-wrap gap-1">
                {q.chips.map(chip => (
                  <button key={chip} type="button" disabled={busy} onClick={() => void answer(q.id, chip)}
                          className="rounded border border-bdr bg-white/5 px-2 py-0.5 text-xs text-text-p hover:bg-white/10 disabled:opacity-40">
                    {chip}
                  </button>
                ))}
              </div>
            </div>
          ))}

          {proposal?.confirmations.map(c => <p key={c} className="text-xs text-acc-yellow">Check: {c}</p>)}
          {proposal?.notes.map(n => <p key={n} className="text-xs text-text-s">Note: {n}</p>)}

          {proposal?.pipelines.map(p => (
            <section key={p.tag} aria-label={p.tag} className="mt-2 rounded border border-bdr bg-white/5 p-2">
              <div className="text-sm font-semibold text-text-p">{p.tag}</div>
              <div className="text-xs text-text-s">{p.summary}</div>
              <button type="button" className="mt-1 flex items-center gap-1 text-xs text-text-s hover:text-text-p"
                      aria-expanded={shownXml === p.tag} onClick={() => setShownXml(shownXml === p.tag ? null : p.tag)}>
                {shownXml === p.tag ? <ChevronDown size={12} /> : <ChevronRight size={12} />}
                WatchItem XML (added)
              </button>
              {shownXml === p.tag && (
                <pre className="mt-1 max-h-64 overflow-auto rounded bg-black/30 p-2 text-[11px] text-text-p">{p.xml}</pre>
              )}
            </section>
          ))}

          {!!proposal?.problems.length && (
            <ul aria-label="Problems" className="mt-3 space-y-1">
              {proposal.problems.map((p, i) => (
                <li key={`${p.pipeline}-${p.rule}-${i}`} className={`text-xs ${p.level === 'FAIL' ? 'text-acc-red' : 'text-acc-yellow'}`}>
                  <span className="font-semibold">{p.level}</span> {p.pipeline}: {p.text} [{p.rule}]
                  {p.fix && <div className="ml-3 text-text-s">Fix: {p.fix}</div>}
                </li>
              ))}
            </ul>
          )}
        </div>

        <p role="status" aria-live="polite" className={`mt-2 text-xs ${error ? 'text-acc-red' : 'text-text-s'}`}>
          {error ?? message ?? (proposal?.questions.length ? 'I need one answer.'
            : proposal?.pipelines.length
              ? fails > 0
                ? `${proposal.pipelines.length} pipeline(s) proposed; ${fails} problem(s) must be fixed before Accept.`
                : `${proposal.pipelines.length} pipeline(s) proposed. Accept adds them to the WatchList; Undo takes them out again.`
              : '')}
        </p>

        <div className="mt-3 flex justify-end gap-2">
          <button type="button" onClick={() => void onAccept()} disabled={!canAccept} title={authorHint}
                  className="rounded bg-accent/15 px-3 py-1 text-xs font-medium text-accent hover:bg-accent/25 disabled:opacity-40">
            Accept
          </button>
          <button type="button" onClick={edit} disabled={busy}
                  className="rounded bg-white/5 px-3 py-1 text-xs text-text-s hover:bg-white/10 disabled:opacity-40">
            Edit
          </button>
          <button type="button" onClick={() => void onUndo()} disabled={!canAuthor || busy || !canUndo} title={authorHint}
                  className="rounded bg-white/5 px-3 py-1 text-xs text-text-s hover:bg-white/10 disabled:opacity-40">
            Undo last
          </button>
          <button type="button" onClick={close}
                  className="rounded bg-white/5 px-3 py-1 text-xs text-text-s hover:bg-white/10">
            Cancel
          </button>
        </div>
      </div>
    </div>
  );
}
