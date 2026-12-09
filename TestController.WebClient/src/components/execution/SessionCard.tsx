import React, { useEffect, useMemo, useState } from 'react';
import { useRenderCount } from '../../hooks/useRenderCount';
import { useExecutionDashboard } from '../../hooks/useExecutionDashboard';
import { AgentRow } from './AgentRow';
import { FailurePanel } from './FailurePanel';
import { apiFetch } from '../../lib/api';
import { causeRoles, useFailureAnalysisStore } from '../../stores/failureAnalysisStore';
import type { SessionSummary } from '../../types/execution';

interface Props {
  session: SessionSummary;
  isSelected: boolean;
  onSelect: () => void;
  collapsed?: boolean;
}

const statusClasses: Record<string, { badge: string; label: string }> = {
  Running:        { badge: 'bg-accent/10 text-accent', label: 'Running' },
  Success:        { badge: 'bg-acc-green/10 text-acc-green', label: 'Succeeded' },
  Failed:         { badge: 'bg-acc-red/10 text-acc-red', label: 'Failed' },
  PartialFailure: { badge: 'bg-acc-amber/10 text-acc-amber', label: 'Completed with failures' },
  Cancelled:      { badge: 'bg-acc-amber/10 text-acc-amber', label: 'Cancelled' },
  Queued:         { badge: 'bg-bg-surface text-text-muted', label: 'Queued' },
};

export function SessionCard({
  session, isSelected, onSelect, collapsed = false
}: Props) {
  useRenderCount('SessionCard');
  const [isExpanded, setIsExpanded] = useState(!collapsed);
  const { selectAgent } = useExecutionDashboard();
  const style = statusClasses[session.status] || statusClasses.Queued;

  const analysis = useFailureAnalysisStore(s => s.analyses[session.sessionId]);
  const loadAnalysis = useFailureAnalysisStore(s => s.load);
  const hasFailures = !session.isDemo && (session.failedActions > 0 || session.status === 'Failed' || session.status === 'PartialFailure');
  useEffect(() => {
    if (hasFailures) void loadAnalysis(session.sessionId, `${session.failedActions}|${session.completedActions}|${session.status}`);
  }, [hasFailures, loadAnalysis, session.sessionId, session.failedActions, session.completedActions, session.status]);
  const roles = useMemo(() => causeRoles(analysis), [analysis]);

  const handleCancel = async (e: React.MouseEvent) => {
    e.stopPropagation();
    if (!confirm(`Cancel session "${session.watchItemTag}"?`)) return;
    try {
      await apiFetch(
        `/api/execution/${session.sessionId}/cancel`,
        { method: 'POST' });
    } catch { /* handled by apiFetch logging */ }
  };

  return (
    <div className={`bg-bg-card border rounded-lg mb-2 overflow-hidden ${
      isSelected ? 'border-accent border-2' : 'border-bdr'
    }`}>
      {/* Session header */}
      <div
        onClick={() => { setIsExpanded(!isExpanded); onSelect(); }}
        className="flex items-center justify-between px-3.5 py-2.5 cursor-pointer gap-2"
      >
        <div className="flex items-center gap-2 text-sm font-medium">
          <span
            className="text-[10px] text-text-muted transition-transform duration-200"
            style={{ transform: isExpanded ? 'rotate(90deg)' : 'rotate(0deg)' }}
          >
            &#9654;
          </span>

          {/* Status badge */}
          <span className={`text-[10px] font-medium px-2 py-0.5 rounded ${style.badge}`}
                title={session.failureVerdict ?? undefined}>
            {style.label}
          </span>

          {/* Sample data, not a real run */}
          {session.isDemo && (
            <span
              className="text-[10px] font-bold px-2 py-0.5 rounded bg-amber-500/20 text-amber-500"
              title="Sample data from the Demo toggle. Not a real pipeline and not counted in the totals."
            >
              DEMO
            </span>
          )}

          {/* Pipeline name */}
          <span className="text-text-primary">{session.watchItemTag}</span>

          {/* A patch run is listed under its patch build, with the product build beside it */}
          {session.patchBuildNumber ? (
            <>
              <span className="text-[11px] font-mono text-text-muted" title={session.buildLabel}>
                {session.patchBuildNumber}
              </span>
              {session.buildNumber && (
                <span className="text-[11px] font-mono text-text-muted" title="Product build the patch was installed on">
                  base {session.buildNumber}
                </span>
              )}
            </>
          ) : (session.buildLabel || session.buildNumber) && (
            <span className="text-[11px] font-mono text-text-muted">
              {session.buildLabel || session.buildNumber}
            </span>
          )}
        </div>

        <div className="flex items-center gap-3 text-[11px] text-text-secondary">
          {/* Triggering user — show the friendly display name (and role) so other
              users can see WHO is running the pipeline; fall back to the raw id. */}
          <span
            className="font-mono text-[9px] px-1.5 py-0.5 rounded bg-bg-surface"
            title={session.owner?.role ? `${session.owner.displayName} · ${session.owner.role}` : undefined}
          >
            {session.owner?.displayName || session.userId}
          </span>

          <span>{(session.agents || []).length} agents</span>
          <span className="font-mono">{session.elapsed}</span>
          <span className="font-medium">{session.progressPercent ?? 0}%</span>

          {session.status === 'Running' && (
            <button
              onClick={handleCancel}
              className="text-[10px] px-2 py-0.5 text-acc-red bg-acc-red/10 border border-acc-red/30 rounded cursor-pointer hover:bg-acc-red/20"
            >
              Cancel
            </button>
          )}
        </div>
      </div>

      {/* Why did this run fail? */}
      {analysis && <FailurePanel analysis={analysis} />}

      {/* Agent rows (expanded) */}
      {isExpanded && (
        <div className="border-t border-bdr">
          {(session.agents || []).map(agent => (
            <AgentRow
              key={agent.agentName}
              agent={agent}
              roles={roles}
              onClick={() => selectAgent(agent.agentName)}
            />
          ))}

          {(session.agents || []).length === 0 && (
            <div className="p-4 text-center text-xs text-text-muted">
              Waiting for agent assignment...
            </div>
          )}
        </div>
      )}
    </div>
  );
}
