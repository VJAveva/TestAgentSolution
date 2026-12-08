import { useEffect } from 'react';
import { usePipelineAssistantStore } from '../../stores/pipelineAssistantStore';

export function formatDuration(seconds: number | null): string {
  if (seconds === null) return '-';
  const s = Math.round(seconds);
  if (s < 60) return `${s} s`;
  if (s < 3600) return `${Math.floor(s / 60)} min ${s % 60} s`;
  return `${Math.floor(s / 3600)} h ${Math.floor((s % 3600) / 60)} min`;
}

const num = (v: number | null) => (v === null ? '-' : v.toFixed(1));

/** Admin > Features: what the Pipeline Assistant learned (with Revert) and how its proposals do. */
export default function PipelineAssistantAdminCard({ canRevert }: { canRevert: boolean }) {
  const { admin, adminMessage, adminError, loadAdmin, forget } = usePipelineAssistantStore();

  useEffect(() => { void loadAdmin(); }, [loadAdmin]);

  const m = admin?.metrics;
  const words = admin?.words ?? [];
  const passRate = !m || m.pipelinesAdded === 0 ? '-'
    : m.firstRunPassRate === null ? `no first run yet (${m.pipelinesAdded} added)`
      : `${Math.round(m.firstRunPassRate * 100)}% (${m.firstRunsKnown} of ${m.pipelinesAdded} added pipelines have run)`;

  return (
    <section aria-label="Pipeline Assistant" className="space-y-2">
      <h3 className="text-sm font-semibold text-text-primary">Pipeline Assistant</h3>
      {adminError && <p role="alert" className="text-xs text-acc-red">{adminError}</p>}
      {m && (
        <dl className="grid max-w-2xl grid-cols-[auto_1fr] gap-x-4 gap-y-1 rounded-lg bg-bg-card p-3 text-xs">
          <dt className="text-text-secondary">Questions per pipeline</dt><dd className="text-text-primary">{num(m.questionsPerPipeline)}</dd>
          <dt className="text-text-secondary">Edits after proposal</dt><dd className="text-text-primary">{num(m.editsAfterProposal)}</dd>
          <dt className="text-text-secondary">First-run pass rate</dt><dd className="text-text-primary">{passRate}</dd>
          <dt className="text-text-secondary">Request to accepted (median)</dt>
          <dd className="text-text-primary">{formatDuration(m.medianRequestToAcceptedSeconds)}</dd>
          <dd className="col-span-2 text-text-secondary">
            {m.requests} request(s), {m.accepts} accepted, {m.pipelinesAdded} pipeline(s) added
          </dd>
        </dl>
      )}
      {admin && (
        <>
          <p className="text-xs text-text-secondary">
            Learned words: a phrase is used without asking after {admin.promoteAfter} identical answers and never while
            answers disagree. Revert forgets it.
          </p>
          {words.length === 0 ? (
            <p className="text-xs text-text-secondary">Nothing learned yet.</p>
          ) : (
            <table className="w-full max-w-4xl rounded-lg bg-bg-card text-xs" aria-label="Learned words">
              <thead>
                <tr className="text-left text-text-secondary">
                  <th className="p-2 font-medium">Phrase</th>
                  <th className="p-2 font-medium">Slot</th>
                  <th className="p-2 font-medium">Status</th>
                  <th className="p-2 font-medium">Evidence</th>
                  <th className="p-2" />
                </tr>
              </thead>
              <tbody>
                {words.map(w => (
                  <tr key={`${w.slot}:${w.phrase}`} className="border-t border-bdr">
                    <td className="p-2 text-text-primary">{w.phrase}</td>
                    <td className="p-2 text-text-secondary">{w.slot}</td>
                    <td className={`p-2 ${w.status === 'Contradicted' ? 'text-acc-yellow' : w.status === 'Learned' ? 'text-acc-green' : 'text-text-secondary'}`}>
                      {w.status}
                    </td>
                    <td className="p-2 text-text-secondary">{w.evidence}</td>
                    <td className="p-2">
                      <button
                        aria-label={`Revert ${w.phrase}`}
                        disabled={!canRevert}
                        title={canRevert ? undefined : 'Reverting needs an Administrator in Secured mode.'}
                        onClick={() => void forget(w.phrase, w.slot)}
                        className="px-2 py-1 text-acc-red hover:underline disabled:opacity-40"
                      >
                        Revert
                      </button>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          )}
          {adminMessage && <p role="status" className="text-xs text-text-secondary">{adminMessage}</p>}
        </>
      )}
    </section>
  );
}
