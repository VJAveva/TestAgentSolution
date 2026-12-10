export interface SessionSummary {
  sessionId: string;
  watchItemTag: string;
  userId: string;
  owner?: RunOwner;
  source: string;
  status: SessionStatus;
  startedUtc: string;
  completedUtc?: string;
  elapsed: string;
  agents: AgentExecution[];
  totalActions: number;
  completedActions: number;
  passedActions: number;
  failedActions: number;
  progressPercent: number;
  lockedAgents: string[];
  buildNumber?: string;
  /** Patch folders installed on top of the product build, in order ("P01, P02"). */
  patches?: string;
  /** Product build plus patches, e.g. "B1 + P01". */
  buildLabel?: string;
  /** [_PatchBuildNumber] of a patch run (its last patch); empty for a non-patch run. */
  patchBuildNumber?: string;
  /** Fabricated by the Demo toggle. Never counted in the real totals. */
  isDemo?: boolean;
  /** One-line "why it failed", saved when the run finished; absent when nothing failed. */
  failureVerdict?: string | null;
}

/// Attribution for who triggered a run (display only — not an authorization input).
export interface RunOwner {
  userId: string;
  displayName: string;
  role: string;
}

export type SessionStatus =
  | 'Running'
  | 'Success'
  | 'Failed'
  | 'PartialFailure'
  | 'Cancelled'
  | 'Queued';

export interface AgentExecution {
  agentName: string;
  status: AgentStatus;
  actions: ActionExecution[];
  completedCount: number;
  totalCount: number;
  progressPercent: number;
  currentAction?: string;
  lastOutput?: string;
}

export type AgentStatus =
  | 'Idle'
  | 'Executing'
  | 'Rebooting'
  | 'Success'
  | 'Failed';

export interface ActionExecution {
  tag: string;
  actionType: string;
  agentName: string;
  command: string;
  status: ActionStatus;
  exitCode?: number;
  errorMessage?: string;
  duration?: string;
  progressPercent?: number;
  startedUtc?: string;
  durationSeconds?: number;
}

export type ActionStatus =
  | 'Pending'
  | 'Running'
  | 'Success'
  | 'Failed'
  | 'Skipped'
  | 'Warning';

export interface DashboardLogEntry {
  timestamp: string;
  sessionId: string;
  agentName: string;
  category: string;
  message: string;
  severity: 'Info' | 'Warning' | 'Error' | 'Success';
}
