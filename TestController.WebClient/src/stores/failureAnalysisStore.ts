import { create } from 'zustand';
import { apiFetch } from '../lib/api';
import type { RunFailureAnalysis, RunFailureReport } from '../types/failureAnalysis';

export type CauseRole = { role: 'Root' | 'Consequence'; text: string };

interface FailureAnalysisState {
  /** Per run: the analysis, or null when nothing failed. */
  analyses: Record<string, RunFailureAnalysis | null>;
  /** The run state each analysis was fetched for, so an unchanged run is not fetched again. */
  signatures: Record<string, string>;
  load: (sessionId: string, signature: string) => Promise<void>;
}

export const useFailureAnalysisStore = create<FailureAnalysisState>((set, get) => ({
  analyses: {},
  signatures: {},

  load: async (sessionId, signature) => {
    if (get().signatures[sessionId] === signature) return;
    set(s => ({ signatures: { ...s.signatures, [sessionId]: signature } }));
    try {
      const report = await apiFetch<RunFailureReport>(`/api/execution/sessions/${encodeURIComponent(sessionId)}/failure-analysis`);
      set(s => ({ analyses: { ...s.analyses, [sessionId]: report.hasFailures ? report.analysis : null } }));
    } catch {
      // Retry on the next change rather than pinning a failed fetch to this signature.
      set(s => {
        const signatures = { ...s.signatures };
        delete signatures[sessionId];
        return { signatures };
      });
    }
  },
}));

const key = (agent: string, step: string) => `${agent.toLowerCase()}\u0001${step}`;

/** Chip roles for one run: root causes get a marker, consequences name their cause. */
export function causeRoles(analysis: RunFailureAnalysis | null | undefined): Map<string, CauseRole> {
  const roles = new Map<string, CauseRole>();
  for (const r of analysis?.rootCauses ?? []) {
    roles.set(key(r.step.agent, r.step.step), { role: 'Root', text: "Root cause of this run's failure" });
    for (const c of r.consequences) {
      const k = key(c.agent, c.step);
      if (!roles.has(k)) roles.set(k, { role: 'Consequence', text: `Consequence of: ${r.step.label}` });
    }
  }
  return roles;
}

/** Dashboard rows name controller steps "Controller" or leave them unnamed; the analysis always says Controller. */
export function roleOf(roles: Map<string, CauseRole>, agent: string, step: string): CauseRole | undefined {
  return roles.get(key(agent || 'Controller', step));
}
